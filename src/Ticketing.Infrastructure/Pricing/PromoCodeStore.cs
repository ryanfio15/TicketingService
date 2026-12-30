using Dapper;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Pricing;
using Ticketing.Domain.Common;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Infrastructure.Pricing;

/// <summary>Dapper implementation of <see cref="IPromoCodeStore"/>.</summary>
/// <param name="connections">Opens the hot-path connections.</param>
/// <param name="tenantContext">The organization the caller acts for.</param>
/// <remarks>
/// Hand-written SQL for the same reason as inventory: the statement's exact shape is the
/// guarantee. An ORM that rewrote the conditional increment into a read and an update would
/// quietly break the one rule this type exists to keep.
/// </remarks>
internal sealed class PromoCodeStore(
    ISqlConnectionFactory connections,
    ITenantContext tenantContext) : IPromoCodeStore
{
    /// <summary>
    /// Takes one use of a code, conditionally, and records who took it — in one transaction.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The counter increment carries its own limit test, exactly as the hold statement does:
    /// <c>WHERE TotalUses &lt; TotalUseLimit</c>. Zero rows affected means the code ran out, and
    /// that answer cannot be raced.
    /// </para>
    /// <para>
    /// The redemption row is inserted first, and its unique index on <c>(PriceRuleId, OrderId)</c>
    /// is what makes a retried checkout take one use rather than two. If the insert finds a
    /// duplicate, this order already holds a use and the statement reports success without
    /// incrementing again.
    /// </para>
    /// <para>
    /// The per-customer limit is counted from the rows rather than from a second counter, because
    /// "how many times has <em>this</em> buyer used it" is a set-membership question. Counted
    /// inside the transaction under UPDLOCK so two concurrent orders from one buyer cannot both
    /// see the count below the limit.
    /// </para>
    /// </remarks>
    private const string ConsumeSql = $"""
        SET NOCOUNT ON;
        SET XACT_ABORT ON;

        DECLARE @Taken bit = 0;

        BEGIN TRANSACTION;

        {SliceGuard.Require}

        IF EXISTS (SELECT 1 FROM PromoCodeRedemptions WITH (UPDLOCK, HOLDLOCK)
                   WHERE OrganizationId = @OrganizationId
                     AND PriceRuleId = @PriceRuleId
                     AND OrderId = @OrderId)
        BEGIN
            -- This order already holds a use. A retry, not a second sale.
            SET @Taken = 1;
        END
        ELSE
        BEGIN
            DECLARE @CustomerUses int =
                (SELECT COUNT(*)
                 FROM   PromoCodeRedemptions WITH (UPDLOCK, HOLDLOCK)
                 WHERE  OrganizationId = @OrganizationId
                   AND  PriceRuleId = @PriceRuleId
                   AND  ReturnedAt IS NULL
                   AND  @CustomerReference IS NOT NULL
                   AND  CustomerReference = @CustomerReference);

            DECLARE @PerCustomerLimit int =
                (SELECT PerCustomerLimit FROM PriceRules
                 WHERE Id = @PriceRuleId AND OrganizationId = @OrganizationId);

            IF @PerCustomerLimit IS NULL OR @CustomerUses < @PerCustomerLimit
            BEGIN
                UPDATE PriceRules
                SET    TotalUses = TotalUses + 1
                WHERE  Id = @PriceRuleId
                  AND  OrganizationId = @OrganizationId
                  AND  (TotalUseLimit IS NULL OR TotalUses < TotalUseLimit);

                IF @@ROWCOUNT = 1
                BEGIN
                    INSERT INTO PromoCodeRedemptions
                        (Id, OrganizationId, PriceRuleId, OrderId, Code, CustomerReference,
                         RedeemedAt, ReturnedAt)
                    VALUES
                        (@RedemptionId, @OrganizationId, @PriceRuleId, @OrderId, @Code,
                         @CustomerReference, @AsOf, NULL);

                    SET @Taken = 1;
                END
            END
        END

        IF @Taken = 1
            COMMIT TRANSACTION;
        ELSE
            ROLLBACK TRANSACTION;

        SELECT @Taken;
        """;

    private const string CountCustomerUsesSql = """
        SELECT COUNT(*)
        FROM   PromoCodeRedemptions
        WHERE  OrganizationId = @OrganizationId
          AND  PriceRuleId = @PriceRuleId
          AND  ReturnedAt IS NULL
          AND  CustomerReference = @CustomerReference;
        """;

    /// <summary>
    /// Gives back every use an order took, and decrements the counters that justified them.
    /// </summary>
    /// <remarks>
    /// Both halves in one transaction, and guarded by <c>ReturnedAt IS NULL</c> so a void applied
    /// twice returns the use once. Without the guard, a repeated void would hand a campaign more
    /// uses than it ever had.
    /// </remarks>
    private const string ReturnSql = """
        SET NOCOUNT ON;
        SET XACT_ABORT ON;

        DECLARE @Returned TABLE (PriceRuleId uniqueidentifier NOT NULL);

        BEGIN TRANSACTION;

        UPDATE PromoCodeRedemptions
        SET    ReturnedAt = @AsOf
        OUTPUT inserted.PriceRuleId INTO @Returned (PriceRuleId)
        WHERE  OrganizationId = @OrganizationId
          AND  OrderId = @OrderId
          AND  ReturnedAt IS NULL;

        -- Checked afterwards, because the order does not say which events its codes were for. The
        -- shared lock is taken before the commit, which is what a move waits for.
        IF EXISTS (
            SELECT 1
            FROM   (SELECT DISTINCT dbo.SliceOf(PriceRuleId) AS SliceId FROM @Returned) r
            WHERE  r.SliceId > 1
              AND  NOT EXISTS (
                       SELECT 1 FROM dbo.SliceOwnership o WITH (HOLDLOCK)
                       WHERE  o.SliceId = r.SliceId AND o.State IN (N'Owned', N'Closing')))
            THROW 51001, N'The slice is moving to another shard.', 1;

        IF EXISTS (SELECT 1 FROM @Returned)
        BEGIN
            UPDATE r
            SET    TotalUses = CASE WHEN r.TotalUses >= g.Returned
                                    THEN r.TotalUses - g.Returned
                                    ELSE 0 END
            FROM   PriceRules r
                   INNER JOIN (SELECT PriceRuleId, COUNT(*) AS Returned
                               FROM   @Returned
                               GROUP BY PriceRuleId) g ON g.PriceRuleId = r.Id;
        END

        COMMIT TRANSACTION;

        SELECT COUNT(*) FROM @Returned;
        """;

    /// <inheritdoc />
    public async Task<int> CountCustomerUsesAsync(
        Guid priceRuleId,
        string? customerReference,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(customerReference))
        {
            // An anonymous buyer has no history to count. Per-customer limits simply do not apply
            // to them, which is honest: there is nothing to identify them by.
            return 0;
        }

        await using var connection = await connections.OpenAsync(cancellationToken)
            .ConfigureAwait(false);

        return await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(
                CountCustomerUsesSql,
                new
                {
                    OrganizationId = tenantContext.OrganizationId,
                    PriceRuleId = priceRuleId,
                    CustomerReference = customerReference,
                },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> TryConsumeAsync(
        Guid priceRuleId,
        Guid orderId,
        string code,
        string? customerReference,
        DateTimeOffset asOf,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken)
            .ConfigureAwait(false);

        var taken = await connection.ExecuteScalarAsync<bool>(
            new CommandDefinition(
                ConsumeSql,
                new
                {
                    Slice = SliceGuard.SliceOf(priceRuleId),
                    RedemptionId = RoutedId.CreateBeside(priceRuleId),
                    OrganizationId = tenantContext.OrganizationId,
                    PriceRuleId = priceRuleId,
                    OrderId = orderId,
                    Code = code.Trim().ToUpperInvariant(),
                    CustomerReference = string.IsNullOrWhiteSpace(customerReference)
                        ? null
                        : customerReference.Trim(),
                    AsOf = asOf,
                },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

        return taken;
    }

    /// <inheritdoc />
    public async Task<int> ReturnForOrderAsync(
        Guid orderId,
        Guid organizationId,
        DateTimeOffset asOf,
        CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenAsync(cancellationToken)
            .ConfigureAwait(false);

        return await connection.ExecuteScalarAsync<int>(
            new CommandDefinition(
                ReturnSql,
                new
                {
                    OrganizationId = organizationId,
                    OrderId = orderId,
                    AsOf = asOf,
                },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
    }
}
