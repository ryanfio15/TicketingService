using System.Text.Json;
using Dapper;
using Ticketing.Application.Reporting;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Infrastructure.Reporting;

/// <summary>
/// Reporting reads and the rollup rebuild, in hand-written SQL (spec section 12.7).
/// </summary>
/// <remarks>
/// Dapper rather than EF Core throughout, for the reason CLAUDE.md gives for the other hot paths:
/// these are aggregations over the largest tables in the schema, and the shape of the query is
/// the thing worth reviewing. Every statement is parameterised; nothing here interpolates a
/// caller's value.
///
/// Days are each venue's own. Every query joins to <see cref="VenueZones"/>, which lists the
/// organization's venues with their time zones, or only the venue the caller filtered by. Zones go
/// in as Windows ids because SQL Server on Windows will not accept an IANA name — the one place in
/// this system where the two naming schemes have to meet.
/// </remarks>
/// <param name="connections">Opens connections for the hot paths.</param>
/// <param name="shards">Asks every shard, for reports, which span events.</param>
internal sealed class ReportingRepository(
    ISqlConnectionFactory connections,
    ShardFanOut shards) : IReportingRepository
{
    /// <summary>Turns the <c>@VenueZones</c> parameter into rows to join to.</summary>
    private const string VenueZones = """
        SELECT VenueId, Zone
        FROM OPENJSON(@VenueZones) WITH (VenueId uniqueidentifier, Zone nvarchar(64))
        """;

    /// <summary>What a frozen breakdown adds up to per unit, for the order line <c>l</c>.</summary>
    /// <remarks>
    /// The numbers are <c>PricingStage</c>: 6 is fees, 7 is tax, and a reduction in any stage before
    /// those is a discount. A line added by an exchange has no breakdown, only a reference to the
    /// exchange, so its whole price counts as gross.
    /// </remarks>
    private const string Breakdown = """
        SELECT
            ISNULL(-SUM(CASE WHEN c.Stage < 6 AND c.Amount < 0 THEN c.Amount END), 0) AS Discount,
            ISNULL(SUM(CASE WHEN c.Stage = 6 THEN c.Amount END), 0) AS Fee,
            ISNULL(SUM(CASE WHEN c.Stage = 7 THEN c.Amount END), 0) AS Tax
        FROM OPENJSON(CASE WHEN ISJSON(l.Breakdown) = 1 THEN l.Breakdown END)
            WITH (Stage int '$.stage', Amount decimal(19, 4) '$.amount.amount') c
        """;

    /// <inheritdoc />
    public async Task<bool> VenueExistsAsync(
        Guid organizationId,
        Guid venueId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT COUNT(*) FROM Venues WHERE OrganizationId = @OrganizationId AND Id = @VenueId;
            """;

        await using var connection = await connections
            .OpenAsync(cancellationToken)
            .ConfigureAwait(false);

        return await connection
            .ExecuteScalarAsync<int>(new CommandDefinition(
                sql,
                new { OrganizationId = organizationId, VenueId = venueId },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false) > 0;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TaxReviewRow>> ReadTaxReviewAsync(
        Guid organizationId,
        (DateTimeOffset ConfirmedAt, Guid OrderId)? after,
        int limit,
        CancellationToken cancellationToken)
    {
        // Paid orders only: tax on an order nobody paid for is owed to nobody.
        const string sql = $"""
            SELECT TOP (@Limit)
                o.Id AS OrderId,
                o.ConfirmedAt,
                o.Status,
                o.Total,
                ISNULL(tax.Charged, 0) AS TaxCharged,
                o.RefundedAmount AS Refunded,
                o.Currency
            FROM Orders o
            OUTER APPLY (
                SELECT SUM(b.Tax * l.Quantity) AS Charged
                FROM OrderLines l
                CROSS APPLY ({Breakdown}) b
                WHERE l.OrderId = o.Id
            ) tax
            WHERE o.OrganizationId = @OrganizationId
              AND o.RequiresTaxReview = 1
              AND o.ConfirmedAt IS NOT NULL
              AND (@AfterAt IS NULL
                   OR o.ConfirmedAt > @AfterAt
                   OR (o.ConfirmedAt = @AfterAt AND o.Id > @AfterId))
            ORDER BY o.ConfirmedAt, o.Id;
            """;

        var answers = await shards
            .QuerySqlAsync(
                connection => connection
                    .QueryAsync<TaxReviewRow>(new CommandDefinition(
                    sql,
                    new
                    {
                        OrganizationId = organizationId,
                        AfterAt = after?.ConfirmedAt,
                        AfterId = after?.OrderId,
                        Limit = limit,
                    },
                    cancellationToken: cancellationToken)),
                cancellationToken)
            .ConfigureAwait(false);

        return [.. answers
            .SelectMany(rows => rows)
            .OrderBy(row => row.ConfirmedAt)
            .ThenBy(row => row.OrderId, ShardFanOut.IdOrder)
            .Take(limit)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Guid>> ListOrganizationsWithActivityAsync(
        DateTimeOffset since,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT DISTINCT o.OrganizationId
            FROM Orders o
            WHERE o.ConfirmedAt >= @Since;
            """;

        await using var connection = await connections
            .OpenAsync(cancellationToken)
            .ConfigureAwait(false);

        var rows = await connection
            .QueryAsync<Guid>(new CommandDefinition(
                sql,
                new { Since = since },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        return rows.AsList();
    }

    /// <inheritdoc />
    public async Task<int> RebuildSalesRollupsAsync(
        Guid organizationId,
        DateOnly fromDay,
        DateOnly toDay,
        DateTimeOffset computedAt,
        CancellationToken cancellationToken)
    {
        // Delete and rewrite the span in one transaction. That is what makes a pass idempotent:
        // running it twice leaves the same rows, and a day that was wrong becomes right without
        // anybody reconciling counters. A merge would have to remember to subtract an order that
        // was refunded away.
        //
        // Refunds are apportioned across a line's units rather than attached to one of them: a
        // refund names tickets, and a ticket belongs to a line, so the money comes back to the
        // bucket the line sits in.
        const string sql = $"""
            -- Refunds are apportioned per refunded ticket, not per refund: a refund names
            -- tickets, each ticket belongs to one order line, and a line sits in exactly one
            -- rollup bucket. Dividing the refund across its own tickets and then summing by line
            -- puts the money back where the sale was counted, and works when a refund spans
            -- several lines. Written this way round because aggregating over an outer reference
            -- is not legal T-SQL.
            WITH RefundsByLine AS (
                SELECT
                    t.OrderLineId,
                    SUM(rf.Amount / NULLIF(cnt.Total, 0)) AS Refunded
                FROM Refunds rf
                INNER JOIN RefundTickets rt ON rt.RefundId = rf.Id
                INNER JOIN Tickets t ON t.Id = rt.TicketId
                CROSS APPLY (
                    SELECT COUNT(*) AS Total
                    FROM RefundTickets x
                    WHERE x.RefundId = rf.Id
                ) cnt
                WHERE rf.OrganizationId = @OrganizationId
                  AND rf.Status = 'Succeeded'
                GROUP BY t.OrderLineId
            ),
            VoidsByLine AS (
                SELECT t.OrderLineId, COUNT(*) AS VoidedUnits
                FROM Tickets t
                WHERE t.OrganizationId = @OrganizationId AND t.Status = 'Voided'
                GROUP BY t.OrderLineId
            ),
            -- An exchange adds its replacement as a new line on the same order. What was given up
            -- comes off the line it was sold on, at the price the exchange credited, so the lines
            -- add up to what the buyer paid.
            SurrenderedByLine AS (
                SELECT t.OrderLineId, COUNT(*) AS Units
                FROM Tickets t
                WHERE t.OrganizationId = @OrganizationId AND t.Status = 'Exchanged'
                GROUP BY t.OrderLineId
            ),
            VenueZones AS ({VenueZones}),
            Buckets AS (
                SELECT
                    d.Day,
                    s.ProductId,
                    l.SlotId,
                    o.ChannelId,
                    l.TicketTypeId,
                    k.Units,
                    -- Net taken apart, so gross - discounts + fees + tax always comes back to it.
                    k.Price + (b.Discount - b.Fee - b.Tax) * k.Units AS Gross,
                    b.Discount * k.Units AS Discounts,
                    b.Fee * k.Units + k.ExchangeFee AS Fees,
                    b.Tax * k.Units AS Tax,
                    k.Price + k.ExchangeFee AS Net,
                    ISNULL(r.Refunded, 0) AS Refunded,
                    ISNULL(v.VoidedUnits, 0) AS VoidedUnits,
                    l.Currency
                FROM OrderLines l
                INNER JOIN Orders o ON o.Id = l.OrderId
                INNER JOIN Slots s ON s.Id = l.SlotId
                INNER JOIN Products p ON p.Id = s.ProductId
                INNER JOIN VenueZones z ON z.VenueId = p.VenueId
                CROSS APPLY (
                    SELECT CAST(o.ConfirmedAt AT TIME ZONE 'UTC' AT TIME ZONE z.Zone AS date) AS Day
                ) d
                CROSS APPLY ({Breakdown}) b
                LEFT JOIN RefundsByLine r ON r.OrderLineId = l.Id
                LEFT JOIN VoidsByLine v ON v.OrderLineId = l.Id
                LEFT JOIN SurrenderedByLine x ON x.OrderLineId = l.Id

                -- The exchange that added this line, if one did: they share the hold.
                LEFT JOIN Exchanges e
                    ON  e.OrganizationId = o.OrganizationId
                    AND e.OrderId = o.Id
                    AND e.HoldId = l.HoldId
                    AND e.Status = 'Applied'
                CROSS APPLY (
                    SELECT
                        l.Quantity - ISNULL(x.Units, 0) AS Units,
                        l.LineTotal - l.UnitPrice * ISNULL(x.Units, 0) AS Price,
                        ISNULL(e.Fee, 0) AS ExchangeFee
                ) k
                WHERE o.OrganizationId = @OrganizationId
                  AND o.ConfirmedAt IS NOT NULL
                  AND d.Day BETWEEN @FromDay AND @ToDay
            )
            SELECT
                Day,
                ProductId,
                SlotId,
                ChannelId,
                TicketTypeId,
                SUM(Units) AS Units,
                SUM(Gross) AS Gross,
                SUM(Discounts) AS Discounts,
                SUM(Fees) AS Fees,
                SUM(Tax) AS Tax,
                SUM(Net) AS Net,
                SUM(Refunded) AS Refunded,
                SUM(VoidedUnits) AS VoidedUnits,
                MIN(Currency) AS Currency
            INTO #Rollups
            FROM Buckets
            GROUP BY Day, ProductId, SlotId, ChannelId, TicketTypeId

            -- A sale exchanged away entirely leaves nothing to report here.
            HAVING SUM(Units) <> 0 OR SUM(Net) <> 0 OR SUM(Refunded) <> 0 OR SUM(VoidedUnits) <> 0;

            BEGIN TRANSACTION;

            DELETE FROM SalesRollups
            WHERE OrganizationId = @OrganizationId AND Day BETWEEN @FromDay AND @ToDay;

            INSERT INTO SalesRollups (
                Id, OrganizationId, Day, ProductId, SlotId, ChannelId, TicketTypeId,
                Units, Gross, Discounts, Fees, Tax, Net, Refunded, VoidedUnits, Currency, ComputedAt)
            SELECT
                NEWID(), @OrganizationId, r.Day, r.ProductId, r.SlotId, r.ChannelId, r.TicketTypeId,
                r.Units, r.Gross, r.Discounts, r.Fees, r.Tax, r.Net, r.Refunded, r.VoidedUnits, r.Currency, @ComputedAt
            FROM #Rollups r;

            COMMIT TRANSACTION;

            DROP TABLE #Rollups;

            SELECT COUNT(*) FROM SalesRollups
            WHERE OrganizationId = @OrganizationId AND Day BETWEEN @FromDay AND @ToDay;
            """;

        await using var connection = await connections
            .OpenAsync(cancellationToken)
            .ConfigureAwait(false);

        return await connection
            .ExecuteScalarAsync<int>(new CommandDefinition(
                sql,
                new
                {
                    OrganizationId = organizationId,
                    FromDay = fromDay.ToDateTime(TimeOnly.MinValue),
                    ToDay = toDay.ToDateTime(TimeOnly.MinValue),
                    ComputedAt = computedAt,
                    VenueZones = await ListVenueZonesAsync(
                        connection, organizationId, venueId: null, cancellationToken)
                        .ConfigureAwait(false),
                },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<SalesReportData> ReadSalesAsync(
        Guid organizationId,
        SalesReportQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        // The grouping decides which columns survive. It comes from a validated enum and is
        // turned into SQL by a switch over constants here, never by interpolating a caller's
        // string: everything a caller supplies is a parameter.
        var (keyExpression, groupBy, dayColumn, productColumn, slotColumn, channelColumn, typeColumn) =
            query.GroupBy switch
            {
                SalesGrouping.Product => ("CONVERT(nvarchar(36), ProductId)", "ProductId", "NULL", "ProductId", "NULL", "NULL", "NULL"),
                SalesGrouping.Slot => ("CONVERT(nvarchar(36), SlotId)", "SlotId", "NULL", "NULL", "SlotId", "NULL", "NULL"),
                SalesGrouping.Channel => ("ISNULL(CONVERT(nvarchar(36), ChannelId), 'direct')", "ChannelId", "NULL", "NULL", "NULL", "ChannelId", "NULL"),
                SalesGrouping.TicketType => ("CONVERT(nvarchar(36), TicketTypeId)", "TicketTypeId", "NULL", "NULL", "NULL", "NULL", "TicketTypeId"),
                _ => ("CONVERT(nvarchar(10), Day, 23)", "Day", "Day", "NULL", "NULL", "NULL", "NULL"),
            };

        var sql = $"""
            SELECT
                {keyExpression} AS [Key],
                {dayColumn} AS [Day],
                {productColumn} AS ProductId,
                {slotColumn} AS SlotId,
                {channelColumn} AS ChannelId,
                {typeColumn} AS TicketTypeId,
                SUM(Units) AS Units,
                SUM(Gross) AS Gross,
                SUM(Discounts) AS Discounts,
                SUM(Fees) AS Fees,
                SUM(Tax) AS Tax,
                SUM(Net) AS Net,
                SUM(Refunded) AS Refunded,
                SUM(VoidedUnits) AS VoidedUnits,
                MIN(Currency) AS Currency,
                MIN(ComputedAt) AS ComputedAt
            FROM SalesRollups
            WHERE OrganizationId = @OrganizationId
              AND Day BETWEEN @From AND @To
              AND (@ProductId IS NULL OR ProductId = @ProductId)
              AND (@ChannelId IS NULL OR ChannelId = @ChannelId)
              AND (@VenueId IS NULL OR ProductId IN (
                  SELECT p.Id FROM Products p
                  WHERE p.OrganizationId = @OrganizationId AND p.VenueId = @VenueId))
            GROUP BY {groupBy}
            ORDER BY {groupBy};
            """;

        var answers = await shards
            .QuerySqlAsync(
                connection => connection
                    .QueryAsync<SalesRowWithStaleness>(new CommandDefinition(
                    sql,
                    new
                    {
                        OrganizationId = organizationId,
                        From = query.From.ToDateTime(TimeOnly.MinValue),
                        To = query.To.ToDateTime(TimeOnly.MinValue),
                        query.ProductId,
                        query.ChannelId,
                        query.VenueId,
                    },
                    cancellationToken: cancellationToken)),
                cancellationToken)
            .ConfigureAwait(false);

        // A channel or a day has sales on many shards. Only days have an order worth keeping.
        var totals = answers
            .SelectMany(rows => rows)
            .GroupBy(row => row.Key, StringComparer.Ordinal)
            .Select(SalesRowWithStaleness.Total)
            .OrderBy(row => row.Day)
            .ToList();

        return new SalesReportData(
            totals.Select(row => row.ToRow()).ToList(),
            totals.Count == 0 ? null : totals.Min(row => row.ComputedAt));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RefundReportRow>> ReadRefundsAsync(
        Guid organizationId,
        DateOnly from,
        DateOnly to,
        Guid? venueId,
        CancellationToken cancellationToken)
    {
        // Refunds and voids in one list, because to a finance reader they are the same question —
        // "what did we give back, and who decided?" — differing only in whether money moved.
        const string sql = $"""
            WITH VenueZones AS ({VenueZones})
            SELECT
                'Refund' AS Kind,
                r.CreatedAt AS OccurredAt,
                r.OrderId,
                r.Amount,
                r.Fee,
                r.Currency,
                (SELECT COUNT(*) FROM RefundTickets rt WHERE rt.RefundId = r.Id) AS Units,
                r.Reason,
                r.RequestedBy AS Actor
            FROM Refunds r
            CROSS APPLY (
                -- A refund belongs to the venue of the tickets it gave back, or of the order when it
                -- names none.
                SELECT TOP 1 z.Zone
                FROM (
                    SELECT t.SlotId
                    FROM RefundTickets rt
                    INNER JOIN Tickets t ON t.Id = rt.TicketId
                    WHERE rt.RefundId = r.Id
                    UNION ALL
                    SELECT l.SlotId
                    FROM OrderLines l
                    WHERE l.OrderId = r.OrderId
                      AND NOT EXISTS (SELECT 1 FROM RefundTickets rt WHERE rt.RefundId = r.Id)
                ) given
                INNER JOIN Slots s ON s.Id = given.SlotId
                INNER JOIN Products p ON p.Id = s.ProductId
                INNER JOIN VenueZones z ON z.VenueId = p.VenueId
                ORDER BY given.SlotId
            ) venue
            WHERE r.OrganizationId = @OrganizationId
              AND CAST(r.CreatedAt AT TIME ZONE 'UTC' AT TIME ZONE venue.Zone AS date)
                  BETWEEN @From AND @To

            UNION ALL

            SELECT
                'Void' AS Kind,
                t.UpdatedAt AS OccurredAt,
                t.OrderId,
                0 AS Amount,
                0 AS Fee,
                '' AS Currency,
                1 AS Units,
                t.VoidReason AS Reason,
                a.ActorId AS Actor
            FROM Tickets t
            INNER JOIN Slots s ON s.Id = t.SlotId
            INNER JOIN Products p ON p.Id = s.ProductId
            INNER JOIN VenueZones z ON z.VenueId = p.VenueId
            OUTER APPLY (
                -- The ticket records why it was voided but not by whom; the actor is on the
                -- audit row invariant 9 requires for the same action. Joining to it is what lets
                -- this report answer spec section 12.7's "reason, actor" for a void at all.
                SELECT TOP 1 ae.ActorId
                FROM AuditEntries ae
                WHERE ae.OrganizationId = t.OrganizationId
                  AND ae.EntityName = 'Ticket'
                  AND ae.EntityId = CONVERT(nvarchar(36), t.Id)
                  AND ae.Action = 'Voided'
                ORDER BY ae.At DESC
            ) a
            WHERE t.OrganizationId = @OrganizationId
              AND t.Status = 'Voided'
              AND CAST(t.UpdatedAt AT TIME ZONE 'UTC' AT TIME ZONE z.Zone AS date)
                  BETWEEN @From AND @To

            ORDER BY OccurredAt DESC;
            """;

        var rows = await QueryByVenueDayAsync<RefundReportRow>(
            sql, organizationId, from, to, venueId, cancellationToken).ConfigureAwait(false);

        return [.. rows.OrderByDescending(row => row.OccurredAt)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RedemptionReportRow>> ReadRedemptionsAsync(
        Guid organizationId,
        DateOnly from,
        DateOnly to,
        Guid? venueId,
        CancellationToken cancellationToken)
    {
        // Bucketed by the slot's own local date rather than the scan's: a gate report is read
        // against the performance it belongs to, and a scan at 00:05 for a show that started at
        // 23:30 belongs to that show.
        const string sql = $"""
            WITH VenueZones AS ({VenueZones})
            SELECT
                s.Id AS SlotId,
                s.StartsAt,
                ISNULL(t.Sold, 0) AS Sold,
                ISNULL(t.Admitted, 0) AS Admitted,
                ISNULL(t.Sold, 0) - ISNULL(t.Admitted, 0) AS NoShows,
                ISNULL(r.Rejected, 0) AS RejectedScans,
                ISNULL(r.Duplicates, 0) AS DuplicateScans
            FROM Slots s
            INNER JOIN Products p ON p.Id = s.ProductId
            INNER JOIN VenueZones z ON z.VenueId = p.VenueId
            OUTER APPLY (
                SELECT
                    COUNT(*) AS Sold,
                    COUNT(CASE WHEN t.RedemptionCount > 0 THEN 1 END) AS Admitted
                FROM Tickets t
                WHERE t.SlotId = s.Id AND t.Status IN ('Issued', 'Redeemed')
            ) t
            OUTER APPLY (
                -- A Redemption has no slot of its own: it names a scanned code and, when that
                -- code matched something, a ticket. The slot therefore comes through the ticket,
                -- which also means scans that matched nothing are correctly absent from any
                -- slot's row rather than attributed to an arbitrary one.
                SELECT
                    COUNT(CASE WHEN rd.Result <> 'Accepted' THEN 1 END) AS Rejected,
                    COUNT(CASE WHEN rd.Result = 'AlreadyRedeemed' THEN 1 END) AS Duplicates
                FROM Redemptions rd
                INNER JOIN Tickets rt ON rt.Id = rd.TicketId
                WHERE rt.SlotId = s.Id
                  AND rd.OrganizationId = @OrganizationId
                  AND rd.DryRun = 0
            ) r
            WHERE s.OrganizationId = @OrganizationId
              AND CAST(s.StartsAt AT TIME ZONE 'UTC' AT TIME ZONE z.Zone AS date)
                  BETWEEN @From AND @To
            ORDER BY s.StartsAt;
            """;

        var rows = await QueryByVenueDayAsync<RedemptionReportRow>(
            sql, organizationId, from, to, venueId, cancellationToken).ConfigureAwait(false);

        return [.. rows.OrderBy(row => row.StartsAt)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<InventoryUtilizationRow>> ReadInventoryUtilizationAsync(
        Guid organizationId,
        DateOnly from,
        DateOnly to,
        Guid? venueId,
        CancellationToken cancellationToken)
    {
        // LiveTickets is the drift check spec section 12.7 asks for: a pool's Sold counter must
        // equal the admissions that actually exist for it. Counted here rather than asserted, so
        // the report can show the difference instead of an alert having to explain it.
        const string sql = $"""
            WITH VenueZones AS ({VenueZones})
            SELECT
                p.SlotId,
                s.StartsAt,
                p.ChannelId,
                p.Capacity,
                p.Held,
                p.Sold,
                ISNULL(t.LiveTickets, 0) AS LiveTickets
            FROM InventoryPools p
            INNER JOIN Slots s ON s.Id = p.SlotId
            INNER JOIN Products pr ON pr.Id = s.ProductId
            INNER JOIN VenueZones z ON z.VenueId = pr.VenueId
            OUTER APPLY (
                SELECT COUNT(*) AS LiveTickets
                FROM Tickets t
                INNER JOIN OrderLines l ON l.Id = t.OrderLineId
                INNER JOIN Holds h ON h.Id = l.HoldId
                WHERE t.SlotId = p.SlotId
                  AND h.PoolId = p.Id
                  AND t.Status IN ('Issued', 'Redeemed')
            ) t
            WHERE p.OrganizationId = @OrganizationId
              AND CAST(s.StartsAt AT TIME ZONE 'UTC' AT TIME ZONE z.Zone AS date)
                  BETWEEN @From AND @To
            ORDER BY s.StartsAt, p.ChannelId;
            """;

        var rows = await QueryByVenueDayAsync<InventoryUtilizationRow>(
            sql, organizationId, from, to, venueId, cancellationToken).ConfigureAwait(false);

        return [.. rows.OrderBy(row => row.StartsAt)];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PartnerStatementRow>> ReadPartnerStatementsAsync(
        Guid organizationId,
        DateOnly from,
        DateOnly to,
        Guid? partnerId,
        CancellationToken cancellationToken)
    {
        // Which direction the money flows depends on the payment mode, which is why the mode is
        // not editable once statements exist. OnAccount: the partner took the buyer's money and
        // owes face value less their net rate. Collected: we took it and owe them commission.
        const string sql = """
            SELECT
                pt.Id AS PartnerId,
                pt.LegalName,
                pt.PaymentMode,
                pt.RatePercent,
                ISNULL(sales.Units, 0) AS Units,
                ISNULL(sales.Net, 0) AS GrossSales,
                ISNULL(sales.Refunded, 0) AS Refunds,
                ISNULL(sales.Net, 0) - ISNULL(sales.Refunded, 0) AS NetSales,
                CASE WHEN pt.PaymentMode = 'OnAccount'
                     THEN (ISNULL(sales.Net, 0) - ISNULL(sales.Refunded, 0))
                          * (100 - pt.RatePercent) / 100
                     ELSE 0 END AS AmountOwedToOrganization,
                CASE WHEN pt.PaymentMode = 'Collected'
                     THEN (ISNULL(sales.Net, 0) - ISNULL(sales.Refunded, 0))
                          * pt.RatePercent / 100
                     ELSE 0 END AS CommissionDueToPartner,
                ISNULL(sales.Currency, '') AS Currency
            FROM Partners pt
            OUTER APPLY (
                SELECT
                    SUM(sr.Units) AS Units,
                    SUM(sr.Net) AS Net,
                    SUM(sr.Refunded) AS Refunded,
                    MIN(sr.Currency) AS Currency
                FROM SalesRollups sr
                INNER JOIN Channels c ON c.Id = sr.ChannelId
                WHERE c.PartnerId = pt.Id
                  AND sr.OrganizationId = @OrganizationId
                  AND sr.Day BETWEEN @From AND @To
            ) sales
            WHERE pt.OrganizationId = @OrganizationId
              AND (@PartnerId IS NULL OR pt.Id = @PartnerId)
            ORDER BY pt.LegalName;
            """;

        var answers = await shards
            .QuerySqlAsync(
                connection => connection
                    .QueryAsync<PartnerStatementRow>(new CommandDefinition(
                    sql,
                    new
                    {
                        OrganizationId = organizationId,
                        From = from.ToDateTime(TimeOnly.MinValue),
                        To = to.ToDateTime(TimeOnly.MinValue),
                        PartnerId = partnerId,
                    },
                    cancellationToken: cancellationToken)),
                cancellationToken)
            .ConfigureAwait(false);

        // Every shard lists the same partners, each with what it sold for them.
        return [.. answers
            .SelectMany(rows => rows)
            .GroupBy(row => row.PartnerId)
            .Select(rows => rows.First() with
            {
                Units = rows.Sum(row => row.Units),
                GrossSales = rows.Sum(row => row.GrossSales),
                Refunds = rows.Sum(row => row.Refunds),
                NetSales = rows.Sum(row => row.NetSales),
                AmountOwedToOrganization = rows.Sum(row => row.AmountOwedToOrganization),
                CommissionDueToPartner = rows.Sum(row => row.CommissionDueToPartner),
                Currency = rows.Max(row => row.Currency) ?? string.Empty,
            })];
    }

    private async Task<IReadOnlyList<TRow>> QueryByVenueDayAsync<TRow>(
        string sql,
        Guid organizationId,
        DateOnly from,
        DateOnly to,
        Guid? venueId,
        CancellationToken cancellationToken)
    {
        var answers = await shards
            .QuerySqlAsync(
                async connection => await connection
                    .QueryAsync<TRow>(new CommandDefinition(
                        sql,
                        new
                        {
                            OrganizationId = organizationId,
                            From = from.ToDateTime(TimeOnly.MinValue),
                            To = to.ToDateTime(TimeOnly.MinValue),
                            VenueZones = await ListVenueZonesAsync(
                                connection, organizationId, venueId, cancellationToken)
                                .ConfigureAwait(false),
                        },
                        cancellationToken: cancellationToken))
                    .ConfigureAwait(false),
                cancellationToken)
            .ConfigureAwait(false);

        return [.. answers.SelectMany(rows => rows)];
    }

    /// <summary>The venues a report covers and their time zones, as JSON for OPENJSON.</summary>
    /// <remarks>
    /// Everything in this system stores IANA names, per CLAUDE.md, and SQL Server indexes its zones
    /// by Windows id. A name with no Windows equivalent is passed through as it is.
    /// </remarks>
    private static async Task<string> ListVenueZonesAsync(
        Microsoft.Data.SqlClient.SqlConnection connection,
        Guid organizationId,
        Guid? venueId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT Id, TimeZoneId FROM Venues
            WHERE OrganizationId = @OrganizationId AND (@VenueId IS NULL OR Id = @VenueId);
            """;

        var venues = await connection
            .QueryAsync<(Guid Id, string TimeZoneId)>(new CommandDefinition(
                sql,
                new { OrganizationId = organizationId, VenueId = venueId },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        return JsonSerializer.Serialize(venues.Select(venue => new
        {
            VenueId = venue.Id,
            Zone = TimeZoneInfo.TryConvertIanaIdToWindowsId(venue.TimeZoneId, out var windowsId)
                ? windowsId
                : venue.TimeZoneId,
        }));
    }
    /// <summary>A sales row as it comes back, carrying the rollup timestamp alongside.</summary>
    private sealed class SalesRowWithStaleness
    {
        public string Key { get; init; } = string.Empty;

        public DateTime? Day { get; init; }

        public Guid? ProductId { get; init; }

        public Guid? SlotId { get; init; }

        public Guid? ChannelId { get; init; }

        public Guid? TicketTypeId { get; init; }

        public int Units { get; init; }

        public decimal Gross { get; init; }

        public decimal Discounts { get; init; }

        public decimal Fees { get; init; }

        public decimal Tax { get; init; }

        public decimal Net { get; init; }

        public decimal Refunded { get; init; }

        public int VoidedUnits { get; init; }

        public string Currency { get; init; } = string.Empty;

        public DateTimeOffset ComputedAt { get; init; }

        /// <summary>Adds up one report line's rows from every shard.</summary>
        public static SalesRowWithStaleness Total(IGrouping<string, SalesRowWithStaleness> rows)
        {
            var first = rows.First();

            return new SalesRowWithStaleness
            {
                Key = first.Key,
                Day = first.Day,
                ProductId = first.ProductId,
                SlotId = first.SlotId,
                ChannelId = first.ChannelId,
                TicketTypeId = first.TicketTypeId,
                Units = rows.Sum(row => row.Units),
                Gross = rows.Sum(row => row.Gross),
                Discounts = rows.Sum(row => row.Discounts),
                Fees = rows.Sum(row => row.Fees),
                Tax = rows.Sum(row => row.Tax),
                Net = rows.Sum(row => row.Net),
                Refunded = rows.Sum(row => row.Refunded),
                VoidedUnits = rows.Sum(row => row.VoidedUnits),
                Currency = first.Currency,
                ComputedAt = rows.Min(row => row.ComputedAt),
            };
        }

        public SalesReportRow ToRow() => new(
            Key,
            Day is { } day ? DateOnly.FromDateTime(day) : null,
            ProductId,
            SlotId,
            ChannelId,
            TicketTypeId,
            Units,
            Gross,
            Discounts,
            Fees,
            Tax,
            Net,
            Refunded,
            VoidedUnits,
            Currency);
    }
}
