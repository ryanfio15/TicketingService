using Dapper;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Inventory;
using Ticketing.Domain.Auditing;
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

    /// <summary>
    /// Releases a hold and returns its units, or expires it. Same shape either way.
    /// </summary>
    /// <remarks>
    /// Spec section 6: "Every transition first updates the Hold with WHERE Status = 'Active', and
    /// only adjusts counters if that update hit one row." That ordering is the whole protection.
    /// The hold row is the lock: two concurrent releases both try to move it out of Active, one
    /// loses, and only the winner's OUTPUT reaches the counter update. Adjusting the pool first
    /// and the hold second would let both callers decrement.
    ///
    /// The batched expiry sweep below is the same shape, differing only in the terminal status it
    /// writes and in selecting many rows rather than one.
    /// </remarks>
    private const string ReleaseHoldSql = """
        SET NOCOUNT ON;
        SET XACT_ABORT ON;

        DECLARE @Ended TABLE (PoolId uniqueidentifier NOT NULL, Quantity int NOT NULL);

        BEGIN TRANSACTION;

        UPDATE Holds
        SET    Status = 'Released'
        OUTPUT inserted.PoolId, inserted.Quantity INTO @Ended (PoolId, Quantity)
        WHERE  Id = @HoldId
          AND  OrganizationId = @OrganizationId
          AND  Status = 'Active';

        IF EXISTS (SELECT 1 FROM @Ended)
        BEGIN
            UPDATE p
            SET    Held = p.Held - e.Quantity
            FROM   InventoryPools p
                   INNER JOIN @Ended e ON e.PoolId = p.Id;
        END

        COMMIT TRANSACTION;

        SELECT COUNT(*) FROM @Ended;
        """;

    /// <summary>Moves a hold's units from held to sold.</summary>
    /// <remarks>
    /// The expiry test lives in the WHERE clause, so a hold that lapsed since the caller looked
    /// cannot convert (spec section 6). Held and Sold move in the same statement: doing them
    /// separately would briefly double-count the units and could trip CK_Inventory_Bounds.
    /// </remarks>
    private const string ConvertHoldSql = """
        SET NOCOUNT ON;
        SET XACT_ABORT ON;

        DECLARE @Converted TABLE (PoolId uniqueidentifier NOT NULL, Quantity int NOT NULL);

        BEGIN TRANSACTION;

        UPDATE Holds
        SET    Status = 'Converted'
        OUTPUT inserted.PoolId, inserted.Quantity INTO @Converted (PoolId, Quantity)
        WHERE  Id = @HoldId
          AND  OrganizationId = @OrganizationId
          AND  Status = 'Active'
          AND  ExpiresAt > @AsOf;

        IF EXISTS (SELECT 1 FROM @Converted)
        BEGIN
            UPDATE p
            SET    Held = p.Held - c.Quantity,
                   Sold = p.Sold + c.Quantity
            FROM   InventoryPools p
                   INNER JOIN @Converted c ON c.PoolId = p.Id;
        END

        COMMIT TRANSACTION;

        SELECT COUNT(*) FROM @Converted;
        """;

    /// <summary>Extends a hold once. Touches no counters: the units were already held.</summary>
    private const string ExtendHoldSql = """
        SET NOCOUNT ON;

        UPDATE Holds
        SET    ExpiresAt = @ExpiresAt,
               ExtendedAt = @AsOf
        WHERE  Id = @HoldId
          AND  OrganizationId = @OrganizationId
          AND  Status = 'Active'
          AND  ExpiresAt > @AsOf
          AND  ExtendedAt IS NULL;

        SELECT @@ROWCOUNT;
        """;

    /// <summary>
    /// Expires a batch of lapsed holds across every tenant and returns their units.
    /// </summary>
    /// <remarks>
    /// Batched because an outage or a traffic spike can leave tens of thousands of holds lapsed
    /// at once, and one unbounded UPDATE would hold locks across the whole table while every
    /// buyer waits. TOP with the (Status, ExpiresAt) index seeks straight to the oldest lapsed
    /// rows, so repeated passes make progress without rescanning the terminal ones.
    ///
    /// Several pools may be touched in one pass, so the counter update aggregates by pool first:
    /// without the GROUP BY, a join with two holds against the same pool would apply only one of
    /// them and silently strand the other's units.
    /// </remarks>
    private const string ExpireHoldsSql = """
        SET NOCOUNT ON;
        SET XACT_ABORT ON;

        DECLARE @Expired TABLE (PoolId uniqueidentifier NOT NULL, Quantity int NOT NULL);

        BEGIN TRANSACTION;

        UPDATE TOP (@BatchSize) Holds
        SET    Status = 'Expired'
        OUTPUT inserted.PoolId, inserted.Quantity INTO @Expired (PoolId, Quantity)
        WHERE  Status = 'Active'
          AND  ExpiresAt <= @AsOf;

        IF EXISTS (SELECT 1 FROM @Expired)
        BEGIN
            UPDATE p
            SET    Held = p.Held - e.Quantity
            FROM   InventoryPools p
                   INNER JOIN (SELECT PoolId, SUM(Quantity) AS Quantity
                               FROM   @Expired
                               GROUP BY PoolId) e ON e.PoolId = p.Id;
        END

        COMMIT TRANSACTION;

        SELECT COUNT(*) FROM @Expired;
        """;

    /// <summary>
    /// Resizes a pool and records who did it, in one transaction.
    /// </summary>
    /// <remarks>
    /// Lowering capacity is the same conditional shape as a hold: the comparison is in the WHERE
    /// clause, so it cannot be raced. Reading the counters and deciding in C# would let a sale
    /// land between the read and the write, and the admin would have cancelled it without
    /// knowing.
    ///
    /// The audit row is inserted here rather than through EF afterwards because a capacity change
    /// is a sensitive action (invariant 9). Two separate writes would let a crash leave the
    /// capacity changed with nothing saying who changed it — which is precisely the question an
    /// auditor asks after an oversell.
    ///
    /// When the update is refused, the second SELECT reports the current counters instead, so the
    /// caller can tell the admin how many units are already committed rather than just "no".
    /// </remarks>
    private const string SetCapacitySql = """
        SET NOCOUNT ON;
        SET XACT_ABORT ON;

        DECLARE @Updated TABLE (Capacity int NOT NULL, Held int NOT NULL, Sold int NOT NULL);

        BEGIN TRANSACTION;

        UPDATE InventoryPools
        SET    Capacity = @Capacity
        OUTPUT inserted.Capacity, inserted.Held, inserted.Sold
               INTO @Updated (Capacity, Held, Sold)
        WHERE  Id = @PoolId
          AND  OrganizationId = @OrganizationId
          AND  @Capacity >= Held + Sold;

        IF EXISTS (SELECT 1 FROM @Updated)
        BEGIN
            INSERT INTO AuditEntries
                (Id, OrganizationId, ActorId, EntityName, EntityId, Action, Before, After, At)
            VALUES
                (@AuditId, @OrganizationId, @ActorId, @EntityName, @EntityId, @Action,
                 @Before, @After, @At);
        END

        COMMIT TRANSACTION;

        IF EXISTS (SELECT 1 FROM @Updated)
            SELECT CAST(1 AS bit) AS Applied, Capacity, Held, Sold FROM @Updated;
        ELSE
            SELECT CAST(0 AS bit) AS Applied, Capacity, Held, Sold
            FROM   InventoryPools
            WHERE  Id = @PoolId AND OrganizationId = @OrganizationId;
        """;

    private const string FindHoldSql = """
        SELECT Id AS HoldId, SlotId, PoolId, Quantity, Status
        FROM   Holds
        WHERE  Id = @HoldId
          AND  OrganizationId = @OrganizationId;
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
    public async Task<bool> ReleaseHoldAsync(Guid holdId, CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken)
            .ConfigureAwait(false);

        var released = await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(
                ReleaseHoldSql,
                new
                {
                    HoldId = holdId,
                    OrganizationId = tenantContext.OrganizationId,
                },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        return released == 1;
    }

    /// <inheritdoc />
    public async Task<bool> ConvertHoldAsync(
        Guid holdId,
        DateTimeOffset asOf,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken)
            .ConfigureAwait(false);

        var converted = await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(
                ConvertHoldSql,
                new
                {
                    HoldId = holdId,
                    OrganizationId = tenantContext.OrganizationId,
                    AsOf = asOf,
                },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        return converted == 1;
    }

    /// <inheritdoc />
    public async Task<bool> ExtendHoldAsync(
        Guid holdId,
        DateTimeOffset expiresAt,
        DateTimeOffset asOf,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken)
            .ConfigureAwait(false);

        var extended = await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(
                ExtendHoldSql,
                new
                {
                    HoldId = holdId,
                    OrganizationId = tenantContext.OrganizationId,
                    ExpiresAt = expiresAt,
                    AsOf = asOf,
                },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        return extended == 1;
    }

    /// <inheritdoc />
    public async Task<int> ExpireHoldsAsync(
        DateTimeOffset asOf,
        int batchSize,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken)
            .ConfigureAwait(false);

        return await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(
                ExpireHoldsSql,
                new { AsOf = asOf, BatchSize = batchSize },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<HoldSnapshot?> FindHoldAsync(
        Guid holdId,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken)
            .ConfigureAwait(false);

        return await connection.QuerySingleOrDefaultAsync<HoldSnapshot>(
            new CommandDefinition(
                FindHoldSql,
                new { HoldId = holdId, OrganizationId = tenantContext.OrganizationId },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<CapacityChange?> SetCapacityAsync(
        Guid poolId,
        int capacity,
        AuditEntry audit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(audit);

        await using var connection = await connections.OpenAsync(cancellationToken)
            .ConfigureAwait(false);

        return await connection.QuerySingleOrDefaultAsync<CapacityChange>(
            new CommandDefinition(
                SetCapacitySql,
                new
                {
                    PoolId = poolId,
                    OrganizationId = tenantContext.OrganizationId,
                    Capacity = capacity,
                    AuditId = audit.Id,
                    ActorId = audit.ActorId,
                    EntityName = audit.EntityName,
                    EntityId = audit.EntityId,
                    Action = audit.Action,
                    Before = audit.Before,
                    After = audit.After,
                    At = audit.At,
                },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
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
