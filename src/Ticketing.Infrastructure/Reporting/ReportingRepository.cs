using Dapper;
using Ticketing.Application.Reporting;
using Ticketing.Infrastructure.Persistence;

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
/// Venue-local day bucketing is done with <c>AT TIME ZONE</c>, which SQL Server resolves against
/// the host's time zone database. The venue's IANA identifier is translated to a Windows id on
/// the way in, because SQL Server on Windows will not accept an IANA name — the one place in this
/// system where the two naming schemes have to meet.
/// </remarks>
/// <param name="connections">Opens connections for the hot paths.</param>
internal sealed class ReportingRepository(ISqlConnectionFactory connections) : IReportingRepository
{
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
        const string sql = """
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
            Buckets AS (
                SELECT
                    CAST(o.ConfirmedAt AT TIME ZONE 'UTC' AT TIME ZONE @WindowsTimeZone AS date) AS Day,
                    s.ProductId,
                    l.SlotId,
                    o.ChannelId,
                    l.TicketTypeId,
                    l.Quantity AS Units,
                    l.UnitPrice * l.Quantity AS Gross,
                    l.LineTotal AS Net,
                    ISNULL(r.Refunded, 0) AS Refunded,
                    ISNULL(v.VoidedUnits, 0) AS VoidedUnits,
                    l.Currency
                FROM OrderLines l
                INNER JOIN Orders o ON o.Id = l.OrderId
                INNER JOIN Slots s ON s.Id = l.SlotId
                LEFT JOIN RefundsByLine r ON r.OrderLineId = l.Id
                LEFT JOIN VoidsByLine v ON v.OrderLineId = l.Id
                WHERE o.OrganizationId = @OrganizationId
                  AND o.ConfirmedAt IS NOT NULL
                  AND CAST(o.ConfirmedAt AT TIME ZONE 'UTC' AT TIME ZONE @WindowsTimeZone AS date)
                      BETWEEN @FromDay AND @ToDay
            )
            SELECT
                Day,
                ProductId,
                SlotId,
                ChannelId,
                TicketTypeId,
                SUM(Units) AS Units,
                SUM(Gross) AS Gross,
                SUM(Net) AS Net,
                SUM(Refunded) AS Refunded,
                SUM(VoidedUnits) AS VoidedUnits,
                MIN(Currency) AS Currency
            INTO #Rollups
            FROM Buckets
            GROUP BY Day, ProductId, SlotId, ChannelId, TicketTypeId;

            BEGIN TRANSACTION;

            DELETE FROM SalesRollups
            WHERE OrganizationId = @OrganizationId AND Day BETWEEN @FromDay AND @ToDay;

            INSERT INTO SalesRollups (
                Id, OrganizationId, Day, ProductId, SlotId, ChannelId, TicketTypeId,
                Units, Gross, Discounts, Fees, Tax, Net, Refunded, VoidedUnits, Currency, ComputedAt)
            SELECT
                NEWID(), @OrganizationId, r.Day, r.ProductId, r.SlotId, r.ChannelId, r.TicketTypeId,
                r.Units, r.Gross, 0, 0, 0, r.Net, r.Refunded, r.VoidedUnits, r.Currency, @ComputedAt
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
                    WindowsTimeZone = await ResolveTimeZoneAsync(
                        connection, organizationId, cancellationToken).ConfigureAwait(false),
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
            GROUP BY {groupBy}
            ORDER BY {groupBy};
            """;

        await using var connection = await connections
            .OpenAsync(cancellationToken)
            .ConfigureAwait(false);

        var rows = (await connection
            .QueryAsync<SalesRowWithStaleness>(new CommandDefinition(
                sql,
                new
                {
                    OrganizationId = organizationId,
                    From = query.From.ToDateTime(TimeOnly.MinValue),
                    To = query.To.ToDateTime(TimeOnly.MinValue),
                    query.ProductId,
                    query.ChannelId,
                },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false)).AsList();

        return new SalesReportData(
            rows.Select(row => row.ToRow()).ToList(),
            rows.Count == 0 ? null : rows.Min(row => row.ComputedAt));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RefundReportRow>> ReadRefundsAsync(
        Guid organizationId,
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken)
    {
        // Refunds and voids in one list, because to a finance reader they are the same question —
        // "what did we give back, and who decided?" — differing only in whether money moved.
        const string sql = """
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
            WHERE r.OrganizationId = @OrganizationId
              AND CAST(r.CreatedAt AT TIME ZONE 'UTC' AT TIME ZONE @WindowsTimeZone AS date)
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
              AND CAST(t.UpdatedAt AT TIME ZONE 'UTC' AT TIME ZONE @WindowsTimeZone AS date)
                  BETWEEN @From AND @To

            ORDER BY OccurredAt DESC;
            """;

        return await QueryWithTimeZoneAsync<RefundReportRow>(
            sql, organizationId, from, to, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RedemptionReportRow>> ReadRedemptionsAsync(
        Guid organizationId,
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken)
    {
        // Bucketed by the slot's own local date rather than the scan's: a gate report is read
        // against the performance it belongs to, and a scan at 00:05 for a show that started at
        // 23:30 belongs to that show.
        const string sql = """
            SELECT
                s.Id AS SlotId,
                s.StartsAt,
                ISNULL(t.Sold, 0) AS Sold,
                ISNULL(t.Admitted, 0) AS Admitted,
                ISNULL(t.Sold, 0) - ISNULL(t.Admitted, 0) AS NoShows,
                ISNULL(r.Rejected, 0) AS RejectedScans,
                ISNULL(r.Duplicates, 0) AS DuplicateScans
            FROM Slots s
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
              AND CAST(s.StartsAt AT TIME ZONE 'UTC' AT TIME ZONE @WindowsTimeZone AS date)
                  BETWEEN @From AND @To
            ORDER BY s.StartsAt;
            """;

        return await QueryWithTimeZoneAsync<RedemptionReportRow>(
            sql, organizationId, from, to, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<InventoryUtilizationRow>> ReadInventoryUtilizationAsync(
        Guid organizationId,
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken)
    {
        // LiveTickets is the drift check spec section 12.7 asks for: a pool's Sold counter must
        // equal the admissions that actually exist for it. Counted here rather than asserted, so
        // the report can show the difference instead of an alert having to explain it.
        const string sql = """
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
            OUTER APPLY (
                SELECT COUNT(*) AS LiveTickets
                FROM Tickets t
                WHERE t.SlotId = p.SlotId AND t.Status IN ('Issued', 'Redeemed', 'Exchanged')
            ) t
            WHERE p.OrganizationId = @OrganizationId
              AND CAST(s.StartsAt AT TIME ZONE 'UTC' AT TIME ZONE @WindowsTimeZone AS date)
                  BETWEEN @From AND @To
            ORDER BY s.StartsAt, p.ChannelId;
            """;

        return await QueryWithTimeZoneAsync<InventoryUtilizationRow>(
            sql, organizationId, from, to, cancellationToken).ConfigureAwait(false);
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

        await using var connection = await connections
            .OpenAsync(cancellationToken)
            .ConfigureAwait(false);

        var rows = await connection
            .QueryAsync<PartnerStatementRow>(new CommandDefinition(
                sql,
                new
                {
                    OrganizationId = organizationId,
                    From = from.ToDateTime(TimeOnly.MinValue),
                    To = to.ToDateTime(TimeOnly.MinValue),
                    PartnerId = partnerId,
                },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        return rows.AsList();
    }

    private async Task<IReadOnlyList<TRow>> QueryWithTimeZoneAsync<TRow>(
        string sql,
        Guid organizationId,
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections
            .OpenAsync(cancellationToken)
            .ConfigureAwait(false);

        var rows = await connection
            .QueryAsync<TRow>(new CommandDefinition(
                sql,
                new
                {
                    OrganizationId = organizationId,
                    From = from.ToDateTime(TimeOnly.MinValue),
                    To = to.ToDateTime(TimeOnly.MinValue),
                    WindowsTimeZone = await ResolveTimeZoneAsync(
                        connection, organizationId, cancellationToken).ConfigureAwait(false),
                },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        return rows.AsList();
    }

    /// <summary>
    /// The time zone a report's days are bucketed in, as a name SQL Server will accept.
    /// </summary>
    /// <remarks>
    /// Spec section 12.7: "Date filters use the venue's time zone." An organization with venues in
    /// several zones has no single answer, and this takes the first venue's — which is correct for
    /// the common case and wrong for a multi-region operator. Recorded as a limitation rather than
    /// hidden: the honest fix is a venue filter on every report, which changes the API contract
    /// and belongs in a version that can afford it.
    ///
    /// The translation exists because SQL Server on Windows indexes its time zones by Windows id
    /// while everything in this system stores IANA, per CLAUDE.md. On Linux it accepts IANA
    /// directly, so the lookup is attempted and the original returned when it fails.
    /// </remarks>
    private static async Task<string> ResolveTimeZoneAsync(
        Microsoft.Data.SqlClient.SqlConnection connection,
        Guid organizationId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT TOP 1 TimeZoneId FROM Venues
            WHERE OrganizationId = @OrganizationId
            ORDER BY Name;
            """;

        var ianaId = await connection
            .ExecuteScalarAsync<string?>(new CommandDefinition(
                sql,
                new { OrganizationId = organizationId },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(ianaId))
        {
            return "UTC";
        }

        return TimeZoneInfo.TryConvertIanaIdToWindowsId(ianaId, out var windowsId)
            ? windowsId
            : ianaId;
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
