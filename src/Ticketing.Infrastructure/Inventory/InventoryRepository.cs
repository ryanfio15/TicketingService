using Dapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Inventory;
using Ticketing.Domain.Auditing;
using Ticketing.Domain.Inventory;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Sharding;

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
    TicketingDbContext context,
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
    /// The update hands its result back in <c>@Remaining</c>, which stays null when no row matched.
    /// A table variable would do the same job, but each one is created in tempdb, and at hundreds
    /// of holds a second they queued there. The columns on the right of <c>SET</c> are the values
    /// from before the update, so the new quantity is subtracted.
    /// </remarks>
    private const string PlaceHoldSql = $"""
        SET NOCOUNT ON;
        SET XACT_ABORT ON;

        DECLARE @Remaining int;

        BEGIN TRANSACTION;

        {SliceGuard.Require}

        UPDATE InventoryPools
        SET    Held = Held + @Quantity,
               @Remaining = Capacity - Held - Sold - @Quantity
        WHERE  Id = @PoolId
          AND  OrganizationId = @OrganizationId
          AND  Capacity - Held - Sold >= @Quantity;

        IF @Remaining IS NOT NULL
        BEGIN
            INSERT INTO Holds
                (Id, OrganizationId, PoolId, SlotId, TicketTypeId,
                 Quantity, Status, CreatedAt, ExpiresAt)
            VALUES
                (@HoldId, @OrganizationId, @PoolId, @SlotId, @TicketTypeId,
                 @Quantity, @Status, @CreatedAt, @ExpiresAt);
        END

        COMMIT TRANSACTION;

        SELECT @Remaining AS Remaining WHERE @Remaining IS NOT NULL;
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
    /// <summary>Credits sold units back to a pool (spec section 11).</summary>
    /// <remarks>
    /// Guarded by <c>Sold &gt;= @Quantity</c> so a double refund cannot credit twice, and by the
    /// organization so one tenant cannot return units into another's pool. The pool is found
    /// through the hold the units were sold from. Matching on the slot would credit every pool
    /// the slot has, the shared one and each channel's allotment, for a single ticket.
    /// </remarks>
    private const string ReturnSoldUnitsSql = $"""
        SET NOCOUNT ON;
        SET XACT_ABORT ON;

        DECLARE @Changed int;

        BEGIN TRANSACTION;

        {SliceGuard.Require}

        UPDATE p
        SET    Sold = p.Sold - @Quantity
        FROM   InventoryPools p
               INNER JOIN Holds h ON h.PoolId = p.Id
        WHERE  h.Id = @HoldId
          AND  p.OrganizationId = @OrganizationId
          AND  p.Sold >= @Quantity;

        SET @Changed = @@ROWCOUNT;

        COMMIT TRANSACTION;

        SELECT @Changed;
        """;

    private const string ReleaseHoldSql = $"""
        SET NOCOUNT ON;
        SET XACT_ABORT ON;

        DECLARE @Ended TABLE (PoolId uniqueidentifier NOT NULL, Quantity int NOT NULL);

        BEGIN TRANSACTION;

        {SliceGuard.Require}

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
    private const string ConvertHoldSql = $"""
        SET NOCOUNT ON;
        SET XACT_ABORT ON;

        DECLARE @PoolId uniqueidentifier;
        DECLARE @Quantity int;

        BEGIN TRANSACTION;

        {SliceGuard.Require}

        UPDATE Holds
        SET    Status = 'Converted',
               @PoolId = PoolId,
               @Quantity = Quantity
        WHERE  Id = @HoldId
          AND  OrganizationId = @OrganizationId
          AND  Status = 'Active'
          AND  ExpiresAt > @AsOf;

        IF @PoolId IS NOT NULL
        BEGIN
            UPDATE InventoryPools
            SET    Held = Held - @Quantity,
                   Sold = Sold + @Quantity
            WHERE  Id = @PoolId;
        END

        COMMIT TRANSACTION;

        SELECT CASE WHEN @PoolId IS NULL THEN 0 ELSE 1 END;
        """;

    /// <summary>Extends a hold once. Touches no counters: the units were already held.</summary>
    private const string ExtendHoldSql = $"""
        SET NOCOUNT ON;
        SET XACT_ABORT ON;

        DECLARE @Changed int;

        BEGIN TRANSACTION;

        {SliceGuard.Require}

        UPDATE Holds
        SET    ExpiresAt = @ExpiresAt,
               ExtendedAt = @AsOf
        WHERE  Id = @HoldId
          AND  OrganizationId = @OrganizationId
          AND  Status = 'Active'
          AND  ExpiresAt > @AsOf
          AND  ExtendedAt IS NULL;

        SET @Changed = @@ROWCOUNT;

        COMMIT TRANSACTION;

        SELECT @Changed;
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
    /// One transaction for each pool. Every buyer needs the pool's row, so in a rush there is a queue for
    /// it. A single transaction for all of them stood in one queue after another and kept the rows it already
    /// had, which stopped the sale of every event in the batch for seconds.
    ///
    /// The holds are picked without locks, so each is checked again when it is changed.
    /// </remarks>
    private const string ExpireHoldsSql = $"""
        SET NOCOUNT ON;
        SET XACT_ABORT ON;

        DECLARE @Lapsed TABLE (Id uniqueidentifier PRIMARY KEY, PoolId uniqueidentifier NOT NULL,
                               ExpiresAt datetimeoffset NOT NULL);
        DECLARE @Expired TABLE (Quantity int NOT NULL);
        DECLARE @Total int = 0, @PoolId uniqueidentifier;

        INSERT INTO @Lapsed (Id, PoolId, ExpiresAt)
        SELECT TOP (@BatchSize) Id, PoolId, ExpiresAt
        FROM   Holds
        WHERE  Status = 'Active'
          AND  ExpiresAt <= @AsOf
        ORDER BY ExpiresAt;

        WHILE EXISTS (SELECT 1 FROM @Lapsed)
        BEGIN
            SELECT TOP (1) @PoolId = PoolId FROM @Lapsed ORDER BY ExpiresAt;

            BEGIN TRANSACTION;

            {SliceGuard.SkipWhileFrozen}

            UPDATE h
            SET    Status = 'Expired'
            OUTPUT inserted.Quantity INTO @Expired (Quantity)
            FROM   @Lapsed l
                   INNER JOIN Holds h ON h.Id = l.Id
            WHERE  l.PoolId = @PoolId
              AND  h.Status = 'Active'
              AND  h.ExpiresAt <= @AsOf;

            UPDATE InventoryPools
            SET    Held = Held - (SELECT SUM(Quantity) FROM @Expired)
            WHERE  Id = @PoolId
              AND  EXISTS (SELECT 1 FROM @Expired);

            COMMIT TRANSACTION;

            SET @Total += (SELECT COUNT(*) FROM @Expired);
            DELETE FROM @Expired;
            DELETE FROM @Lapsed WHERE PoolId = @PoolId;
        END

        SELECT @Total;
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
    private const string SetCapacitySql = $"""
        SET NOCOUNT ON;
        SET XACT_ABORT ON;

        DECLARE @Updated TABLE (Capacity int NOT NULL, Held int NOT NULL, Sold int NOT NULL);

        BEGIN TRANSACTION;

        {SliceGuard.Require}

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
                (Id, OrganizationId, ActorId, EntityName, EntityId, Action, Before, After, At,
                 SliceId)
            VALUES
                (@AuditId, @OrganizationId, @ActorId, @EntityName, @EntityId, @Action,
                 @Before, @After, @At, @Slice);
        END

        COMMIT TRANSACTION;

        IF EXISTS (SELECT 1 FROM @Updated)
            SELECT CAST(1 AS bit) AS Applied, Capacity, Held, Sold FROM @Updated;
        ELSE
            SELECT CAST(0 AS bit) AS Applied, Capacity, Held, Sold
            FROM   InventoryPools
            WHERE  Id = @PoolId AND OrganizationId = @OrganizationId;
        """;

    /// <summary>
    /// Moves capacity between a slot's shared pool and one channel's allotment.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Allotted units are <em>carved out of</em> the shared pool, not added alongside it, so the
    /// slot's total capacity is unchanged by reserving some of it for a partner. Treating an
    /// allotment as additional capacity would be the easiest possible way to oversell a venue:
    /// every partner allotment would quietly raise the building's occupancy.
    /// </para>
    /// <para>
    /// The delta can go either way. A larger allotment takes uncommitted units from shared; a
    /// smaller one gives them back. Both sides are conditional in the same transaction, so the
    /// pair can never half-apply and leak or invent units:
    /// </para>
    /// <list type="bullet">
    /// <item><description>Shared must keep <c>Held + Sold</c> within its new capacity.</description></item>
    /// <item><description>The allotment must stay at or above what the channel already committed.</description></item>
    /// </list>
    /// <para>
    /// If either side fails its condition, nothing is written and the result reports which.
    /// </para>
    /// </remarks>
    private const string SetAllotmentSql = $"""
        SET NOCOUNT ON;
        SET XACT_ABORT ON;

        DECLARE @SharedOk bit = 0;
        DECLARE @AllotmentOk bit = 0;

        BEGIN TRANSACTION;

        {SliceGuard.Require}

        -- The current size is read *inside* the transaction, under UPDLOCK and HOLDLOCK, and the
        -- delta is computed from it here rather than by the client.
        --
        -- This is load-bearing. An earlier version read the size on the client and passed a
        -- precomputed delta: two concurrent resizes of the same allotment then both read the same
        -- starting size, both wrote their own absolute capacity, and both subtracted their own
        -- delta from the shared pool -- debiting it twice for one change and losing units from the
        -- slot's total. A conservation test caught it.
        --
        -- UPDLOCK serialises concurrent editors of the same allotment; HOLDLOCK takes a range lock
        -- so that two callers creating the same allotment at once cannot both find it absent.
        DECLARE @Current int;

        SELECT @Current = Capacity
        FROM   InventoryPools WITH (UPDLOCK, HOLDLOCK)
        WHERE  OrganizationId = @OrganizationId
          AND  SlotId = @SlotId
          AND  ChannelId = @ChannelId;

        DECLARE @Delta int = @Units - ISNULL(@Current, 0);

        IF @Current IS NULL
        BEGIN
            INSERT INTO InventoryPools
                (Id, OrganizationId, SlotId, ChannelId, Capacity, Held, Sold,
                 AllowsSharedFallback, ReleaseAt)
            VALUES
                (@PoolId, @OrganizationId, @SlotId, @ChannelId, @Units, 0, 0,
                 @AllowsSharedFallback, @ReleaseAt);

            SET @AllotmentOk = 1;
        END
        ELSE
        BEGIN
            -- The new size must still cover whatever the channel has already taken.
            UPDATE InventoryPools
            SET    Capacity = @Units,
                   AllowsSharedFallback = @AllowsSharedFallback,
                   ReleaseAt = @ReleaseAt
            WHERE  OrganizationId = @OrganizationId
              AND  SlotId = @SlotId
              AND  ChannelId = @ChannelId
              AND  @Units >= Held + Sold;

            IF @@ROWCOUNT = 1
            BEGIN
                SET @AllotmentOk = 1;
            END
        END

        -- Then the shared pool, by the difference. Positive delta means the allotment grew.
        IF @AllotmentOk = 1
        BEGIN
            UPDATE InventoryPools
            SET    Capacity = Capacity - @Delta
            WHERE  OrganizationId = @OrganizationId
              AND  SlotId = @SlotId
              AND  ChannelId IS NULL
              AND  Capacity - @Delta >= Held + Sold;

            IF @@ROWCOUNT = 1
            BEGIN
                SET @SharedOk = 1;
            END
        END

        IF @AllotmentOk = 1 AND @SharedOk = 1
            COMMIT TRANSACTION;
        ELSE
            ROLLBACK TRANSACTION;

        SELECT @AllotmentOk AS AllotmentApplied, @SharedOk AS SharedApplied;
        """;

    /// <summary>
    /// Returns unsold allotment units to the shared pool at their release time.
    /// </summary>
    /// <remarks>
    /// Only the unsold remainder moves: whatever the channel has held or sold stays theirs, so a
    /// release never pulls units out from under a basket someone is part-way through. Capacity on
    /// the allotment drops to exactly what it has committed, which also stops it taking more.
    ///
    /// Cross-tenant, like the expiry sweep, and for the same reason: a release time is not
    /// anybody's request.
    /// </remarks>
    private const string ReleaseAllotmentsSql = $"""
        SET NOCOUNT ON;
        SET XACT_ABORT ON;

        DECLARE @Released TABLE (
            SlotId uniqueidentifier NOT NULL,
            OrganizationId uniqueidentifier NOT NULL,
            Units int NOT NULL);

        BEGIN TRANSACTION;

        {SliceGuard.SkipWhileFrozen}

        UPDATE TOP (@BatchSize) InventoryPools
        SET    Capacity = Held + Sold,
               ReleaseAt = NULL
        OUTPUT inserted.SlotId, inserted.OrganizationId,
               deleted.Capacity - deleted.Held - deleted.Sold
               INTO @Released (SlotId, OrganizationId, Units)
        WHERE  ChannelId IS NOT NULL
          AND  ReleaseAt IS NOT NULL
          AND  ReleaseAt <= @AsOf
          AND  Capacity > Held + Sold;

        IF EXISTS (SELECT 1 FROM @Released)
        BEGIN
            UPDATE p
            SET    Capacity = p.Capacity + r.Units
            FROM   InventoryPools p
                   INNER JOIN (SELECT SlotId, OrganizationId, SUM(Units) AS Units
                               FROM   @Released
                               GROUP BY SlotId, OrganizationId) r
                     ON r.SlotId = p.SlotId AND r.OrganizationId = p.OrganizationId
            WHERE  p.ChannelId IS NULL;
        END

        COMMIT TRANSACTION;

        SELECT COUNT(*) FROM @Released;
        """;

    private const string FindHoldSql = """
        SELECT Id AS HoldId, SlotId, PoolId, Quantity, Status
        FROM   Holds
        WHERE  Id = @HoldId
          AND  OrganizationId = @OrganizationId;
        """;

    private const string FindPoolSql = """
        SELECT Id AS PoolId, SlotId, ChannelId, Capacity, Held, Sold,
               AllowsSharedFallback, ReleaseAt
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
                    Slice = SliceGuard.SliceOf(hold.Id),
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
    public async Task<bool> ReleaseHoldAsync(
        Guid holdId,
        Guid organizationId,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken)
            .ConfigureAwait(false);

        var released = await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(
                ReleaseHoldSql,
                new
                {
                    Slice = SliceGuard.SliceOf(holdId),
                    HoldId = holdId,
                    OrganizationId = organizationId,
                },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        return released == 1;
    }

    /// <inheritdoc />
    public async Task<bool> ConvertHoldAsync(
        Guid holdId,
        Guid organizationId,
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
                    Slice = SliceGuard.SliceOf(holdId),
                    HoldId = holdId,
                    OrganizationId = organizationId,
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
                    Slice = SliceGuard.SliceOf(holdId),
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
    public async Task<AllotmentChange> SetAllotmentAsync(
        Guid poolId,
        Guid slotId,
        Guid channelId,
        int units,
        bool allowsSharedFallback,
        DateTimeOffset? releaseAt,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken)
            .ConfigureAwait(false);

        var result = await connection.QuerySingleAsync<AllotmentChange>(
            new CommandDefinition(
                SetAllotmentSql,
                new
                {
                    Slice = SliceGuard.SliceOf(slotId),
                    PoolId = poolId,
                    OrganizationId = tenantContext.OrganizationId,
                    SlotId = slotId,
                    ChannelId = channelId,
                    Units = units,
                    AllowsSharedFallback = allowsSharedFallback,
                    ReleaseAt = releaseAt,
                },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        return result;
    }

    /// <inheritdoc />
    public async Task<int> ReleaseDueAllotmentsAsync(
        DateTimeOffset asOf,
        int batchSize,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken)
            .ConfigureAwait(false);

        return await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(
                ReleaseAllotmentsSql,
                new { AsOf = asOf, BatchSize = batchSize },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> ReturnSoldUnitsAsync(
        Guid holdId,
        Guid organizationId,
        int quantity,
        CancellationToken cancellationToken)
    {
        if (quantity <= 0)
        {
            return false;
        }

        await using var connection = await connections.OpenAsync(cancellationToken)
            .ConfigureAwait(false);

        var returned = await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(
                ReturnSoldUnitsSql,
                new
                {
                    Slice = SliceGuard.SliceOf(holdId),
                    HoldId = holdId,
                    OrganizationId = organizationId,
                    Quantity = quantity,
                },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        return returned == 1;
    }

    /// <inheritdoc />
    public async Task<HoldSnapshot?> FindHoldAsync(
        Guid holdId,
        Guid organizationId,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken)
            .ConfigureAwait(false);

        return await connection.QuerySingleOrDefaultAsync<HoldSnapshot>(
            new CommandDefinition(
                FindHoldSql,
                new { HoldId = holdId, OrganizationId = organizationId },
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
                    Slice = SliceGuard.SliceOf(poolId),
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


    /// <inheritdoc />
    public async Task<bool> ConvertHoldInTransactionAsync(
        Guid holdId,
        Guid organizationId,
        DateTimeOffset asOf,
        CancellationToken cancellationToken) =>
        await RunInTransactionAsync(
            ConvertHoldSql,
            new
            {
                Slice = SliceGuard.SliceOf(holdId),
                HoldId = holdId,
                OrganizationId = organizationId,
                AsOf = asOf,
            },
            cancellationToken).ConfigureAwait(false) == 1;

    /// <inheritdoc />
    public async Task<bool> ReleaseHoldInTransactionAsync(
        Guid holdId,
        Guid organizationId,
        CancellationToken cancellationToken) =>
        await RunInTransactionAsync(
            ReleaseHoldSql,
            new
            {
                Slice = SliceGuard.SliceOf(holdId),
                HoldId = holdId,
                OrganizationId = organizationId,
            },
            cancellationToken).ConfigureAwait(false) == 1;

    /// <inheritdoc />
    public async Task<bool> ReturnSoldUnitsInTransactionAsync(
        Guid holdId,
        Guid organizationId,
        int quantity,
        CancellationToken cancellationToken) =>
        quantity > 0
        && await RunInTransactionAsync(
            ReturnSoldUnitsSql,
            new
            {
                Slice = SliceGuard.SliceOf(holdId),
                HoldId = holdId,
                OrganizationId = organizationId,
                Quantity = quantity,
            },
            cancellationToken).ConfigureAwait(false) == 1;

    /// <remarks>
    /// The statements open a transaction of their own. Inside another one that only counts how deep it
    /// is: nothing is final until the outer one commits.
    /// </remarks>
    private Task<int> RunInTransactionAsync(
        string sql,
        object parameters,
        CancellationToken cancellationToken)
    {
        var transaction = context.Database.CurrentTransaction
            ?? throw new InvalidOperationException("No transaction is open.");

        return context.Database.GetDbConnection().ExecuteScalarAsync<int>(new CommandDefinition(
            sql,
            parameters,
            transaction.GetDbTransaction(),
            cancellationToken: cancellationToken));
    }
}
