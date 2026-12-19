using Dapper;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Inventory;
using Ticketing.Domain.Inventory;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Inventory;

/// <summary>
/// Dapper implementation of <see cref="IInventoryRepository"/>. The SQL here is the enforcement
/// point for CLAUDE.md invariant 1, so it is written out in full rather than generated.
/// </summary>
/// <param name="connections">Opens the hot-path connections.</param>
/// <param name="tenantContext">The organization the caller acts for.</param>
/// <remarks>
/// <para>
/// <strong>Tenant scoping is by hand here.</strong> Dapper does not see EF Core's global query
/// filters, so every statement in this class carries its own <c>OrganizationId = @OrganizationId</c>
/// predicate. Omitting one would let a caller hold against another tenant's slot by guessing an
/// id, which invariant 7 forbids.
/// </para>
/// <para>
/// <strong>These statements are deliberately not retried.</strong> EF Core's
/// <c>EnableRetryOnFailure</c> does not cover them, and that is the right outcome: a transient
/// failure after the server committed but before the client saw the result would, on retry,
/// take the units a second time. A failed hold surfaces as an error and the buyer tries again,
/// which is safe; a silently doubled hold is not.
/// </para>
/// </remarks>
internal sealed class InventoryRepository(
    ISqlConnectionFactory connections,
    ITenantContext tenantContext) : IInventoryRepository
{
    /// <summary>
    /// Spec section 6's hold statement, with the hold row written in the same transaction.
    /// </summary>
    /// <remarks>
    /// One batch rather than several client round trips, because everything between
    /// <c>BEGIN</c> and <c>COMMIT</c> holds an exclusive lock on the pool row. Sending the
    /// insert separately would stretch that lock across a network hop, and under a thousand
    /// buyers contending for one slot the lock's duration is the whole ballgame.
    ///
    /// The result is read from a table variable rather than <c>@@ROWCOUNT</c>: table variables
    /// are unaffected by the surrounding statements, while <c>@@ROWCOUNT</c> is reset by the
    /// next statement to run and has to be captured the instant the update finishes.
    /// </remarks>
    private const string PlaceHoldSql = """
        SET NOCOUNT ON;
        SET XACT_ABORT ON;

        DECLARE @Taken TABLE (Remaining int NOT NULL);

        BEGIN TRANSACTION;

        UPDATE InventoryPools
        SET    Held = Held + @Quantity
        OUTPUT inserted.Capacity - inserted.Held - inserted.Sold INTO @Taken (Remaining)
        WHERE  Id = @PoolId
          AND  OrganizationId = @OrganizationId
          AND  Capacity - Held - Sold >= @Quantity;

        IF EXISTS (SELECT 1 FROM @Taken)
        BEGIN
            INSERT INTO Holds
                (Id, OrganizationId, PoolId, SlotId, TicketTypeId,
                 Quantity, Status, CreatedAt, ExpiresAt)
            VALUES
                (@HoldId, @OrganizationId, @PoolId, @SlotId, @TicketTypeId,
                 @Quantity, @Status, @CreatedAt, @ExpiresAt);
        END

        COMMIT TRANSACTION;

        SELECT Remaining FROM @Taken;
        """;

    private const string FindPoolSql = """
        SELECT Id AS PoolId, SlotId, ChannelId, Capacity, Held, Sold
        FROM   InventoryPools
        WHERE  OrganizationId = @OrganizationId
          AND  SlotId = @SlotId
          AND  ((@ChannelId IS NULL AND ChannelId IS NULL) OR ChannelId = @ChannelId);
        """;

    /// <inheritdoc />
    public async Task<HoldPlacement?> PlaceHoldAsync(Hold hold, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(hold);

        await using var connection = await connections.OpenAsync(cancellationToken)
            .ConfigureAwait(false);

        var remaining = await connection.QuerySingleOrDefaultAsync<int?>(
            new CommandDefinition(
                PlaceHoldSql,
                new
                {
                    HoldId = hold.Id,
                    OrganizationId = tenantContext.OrganizationId,
                    PoolId = hold.PoolId,
                    SlotId = hold.SlotId,
                    TicketTypeId = hold.TicketTypeId,
                    Quantity = hold.Quantity,
                    Status = hold.Status.ToString(),
                    CreatedAt = hold.CreatedAt,
                    ExpiresAt = hold.ExpiresAt,
                },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        // No row means the WHERE clause did not match: not enough units, or no such pool in this
        // organization. Both are "you cannot have these units", and the caller must not be able
        // to tell a rival tenant's slot id apart from a sold-out one.
        return remaining is { } available
            ? new HoldPlacement(hold.Id, available)
            : null;
    }

    /// <inheritdoc />
    public async Task<PoolSnapshot?> FindPoolAsync(
        Guid slotId,
        Guid? channelId,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken)
            .ConfigureAwait(false);

        return await connection.QuerySingleOrDefaultAsync<PoolSnapshot>(
            new CommandDefinition(
                FindPoolSql,
                new
                {
                    OrganizationId = tenantContext.OrganizationId,
                    SlotId = slotId,
                    ChannelId = channelId,
                },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }
}
