using Dapper;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Tickets;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Infrastructure.Tickets;

/// <summary>
/// The redemption statement (docs/design/phase1.md section 10, CLAUDE.md invariant 2).
/// </summary>
/// <param name="connections">Opens connections for the hot path.</param>
internal sealed class TicketRedemptionRepository(ISqlConnectionFactory connections)
    : ITicketRedemptionRepository
{
    /// <summary>
    /// Admits a ticket, or does nothing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every condition that decides admission is in the WHERE clause, so the decision and the
    /// write are one statement. Invariant 2 demands that two gates scanning the same ticket at
    /// the same instant produce exactly one <c>Accepted</c>, and a read-then-write cannot do
    /// that at any isolation level short of serialisable: both would read
    /// <c>RedemptionCount = 0</c> and both would admit.
    /// </para>
    /// <para>
    /// The venue test is a subquery on Slots rather than a join, because a ticket for another
    /// venue must leave the counter untouched. Joining would still be correct here, but reads
    /// as though the row might be updated for a non-matching venue.
    /// </para>
    /// <para>
    /// OUTPUT returns what the gate needs to display, taken from the same statement that did the
    /// update: reading it back afterwards would be a second trip that another scan could change
    /// underneath.
    /// </para>
    /// </remarks>
    private const string RedeemSql = $"""
        SET NOCOUNT ON;
        SET XACT_ABORT ON;

        DECLARE @TicketId uniqueidentifier, @OrganizationId uniqueidentifier, @TicketTypeId uniqueidentifier,
                @SlotId uniqueidentifier, @RedemptionCount int, @MaxRedemptions int;

        BEGIN TRANSACTION;

        UPDATE Tickets
        SET    RedemptionCount = RedemptionCount + 1,
               Status = CASE
                            WHEN RedemptionCount + 1 >= MaxRedemptions THEN 'Redeemed'
                            ELSE Status
                        END,
               -- Maintained here too, so an admission shows up in the next manifest delta and a
               -- second gate working offline learns about it (spec section 10).
               UpdatedAt = @Now,
               @TicketId = Id,
               @OrganizationId = OrganizationId,
               @TicketTypeId = TicketTypeId,
               @SlotId = SlotId,
               @RedemptionCount = RedemptionCount + 1,
               @MaxRedemptions = MaxRedemptions
        WHERE  Code = @Code
          AND  [Version] = @Version
          AND  Status = 'Issued'
          AND  RedemptionCount < MaxRedemptions
          AND  @Now >= ValidFrom
          AND  @Now <= ValidTo
          AND  SlotId IN (
                   SELECT s.Id
                   FROM   Slots s
                          INNER JOIN Products p ON p.Id = s.ProductId
                   WHERE  p.VenueId = @VenueId
               );
        
        -- Checked afterwards, because a code does not say which event it is for.
        DECLARE @Slice int = ISNULL(dbo.SliceOf(@TicketId), 1);

        {SliceGuard.Require}

        COMMIT TRANSACTION;

        SELECT @TicketId AS Id, @OrganizationId AS OrganizationId, @TicketTypeId AS TicketTypeId,
               @SlotId AS SlotId, @RedemptionCount AS RedemptionCount, @MaxRedemptions AS MaxRedemptions
        WHERE  @TicketId IS NOT NULL;
        """;

    /// <summary>
    /// Explains a scan that admitted nobody.
    /// </summary>
    /// <remarks>
    /// Deliberately a second statement rather than a richer first one. The admitting statement
    /// stays as narrow as it can be — anything added to it is another way for it to be wrong
    /// under concurrency — and this runs only on the rejection path, where an extra read costs
    /// nothing because nobody is getting in anyway.
    /// </remarks>
    private const string ExplainSql = """
        SET NOCOUNT ON;

        SELECT TOP (1)
               t.Id,
               t.OrganizationId,
               t.TicketTypeId,
               t.SlotId,
               t.Status,
               t.[Version],
               t.RedemptionCount,
               t.MaxRedemptions,
               t.ValidFrom,
               t.ValidTo,
               CAST(CASE WHEN EXISTS (
                   SELECT 1
                   FROM   Slots s
                          INNER JOIN Products p ON p.Id = s.ProductId
                   WHERE  s.Id = t.SlotId AND p.VenueId = @VenueId
               ) THEN 1 ELSE 0 END AS bit) AS AtThisVenue
        FROM   Tickets t
        WHERE  t.Code = @Code;
        """;

    /// <inheritdoc />
    public async Task<RedeemedTicket?> TryRedeemAsync(
        string code,
        int version,
        Guid venueId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken)
            .ConfigureAwait(false);

        return await connection.QuerySingleOrDefaultAsync<RedeemedTicket>(
            new CommandDefinition(
                RedeemSql,
                new { Code = code, Version = version, VenueId = venueId, Now = now },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<string?> FindByIdForScanAsync(
        Guid ticketId,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken)
            .ConfigureAwait(false);

        return await connection.QuerySingleOrDefaultAsync<string?>(
            new CommandDefinition(
                "SELECT TOP (1) Code FROM Tickets WHERE Id = @TicketId;",
                new { TicketId = ticketId },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<ScannedTicket?> FindForExplanationAsync(
        string code,
        Guid venueId,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken)
            .ConfigureAwait(false);

        var row = await connection.QuerySingleOrDefaultAsync<ScannedTicketRow>(
            new CommandDefinition(
                ExplainSql,
                new { Code = code, VenueId = venueId },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        if (row is null)
        {
            return null;
        }

        return new ScannedTicket(
            row.Id,
            row.OrganizationId,
            row.TicketTypeId,
            row.SlotId,
            Enum.Parse<TicketStatus>(row.Status),
            row.Version,
            row.RedemptionCount,
            row.MaxRedemptions,
            row.ValidFrom,
            row.ValidTo,
            row.AtThisVenue);
    }

    private sealed record ScannedTicketRow(
        Guid Id,
        Guid OrganizationId,
        Guid TicketTypeId,
        Guid SlotId,
        string Status,
        int Version,
        int RedemptionCount,
        int MaxRedemptions,
        DateTimeOffset ValidFrom,
        DateTimeOffset ValidTo,
        bool AtThisVenue);
}
