using Ticketing.Domain.Common;

namespace Ticketing.Domain.Pricing;

/// <summary>
/// One use of a promotional code, recorded against the order that used it
/// (docs/design/phase1.md section 7).
/// </summary>
/// <remarks>
/// <para>
/// Two jobs. It counts a buyer's uses, which a single total counter cannot do, and it is the
/// audit trail of who used a code and on what — the question asked when a campaign's numbers do
/// not add up.
/// </para>
/// <para>
/// The unique index on <c>(PriceRuleId, OrderId)</c> is what makes consuming a use idempotent. A
/// retried checkout must consume one use, not two, and the order id is the only thing stable
/// across those retries.
/// </para>
/// <para>
/// A void returns the use and a refund does not (maintainer's decision, 2026-12-19): a void means
/// the sale never really happened, while a refund means the code was used and the buyer changed
/// their mind. <see cref="Returned"/> records which.
/// </para>
/// </remarks>
public sealed class PromoCodeRedemption : Entity
{
    private PromoCodeRedemption(
        Guid id,
        Guid organizationId,
        Guid priceRuleId,
        Guid orderId,
        string code,
        string? customerReference,
        DateTimeOffset redeemedAt) : base(id)
    {
        OrganizationId = organizationId;
        PriceRuleId = priceRuleId;
        OrderId = orderId;
        Code = code;
        CustomerReference = customerReference;
        RedeemedAt = redeemedAt;
    }

    private PromoCodeRedemption()
    {
    }

    /// <summary>Owning tenant. Enforced by an EF Core global query filter.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>The rule whose code was used.</summary>
    public Guid PriceRuleId { get; private set; }

    /// <summary>The order that used it.</summary>
    public Guid OrderId { get; private set; }

    /// <summary>The code as used, uppercased.</summary>
    /// <remarks>
    /// Denormalised from the rule so the trail survives the rule being edited or deleted. A
    /// redemption that could no longer say which code it was would be useless to reconciliation.
    /// </remarks>
    public string Code { get; private set; } = string.Empty;

    /// <summary>The buyer, for per-customer limits. Null when anonymous.</summary>
    public string? CustomerReference { get; private set; }

    /// <summary>When it was used, in UTC.</summary>
    public DateTimeOffset RedeemedAt { get; private set; }

    /// <summary>When the use was given back, in UTC, if it was.</summary>
    public DateTimeOffset? ReturnedAt { get; private set; }

    /// <summary>Whether the use has been given back to the campaign.</summary>
    public bool Returned => ReturnedAt is not null;

    /// <summary>Records a use.</summary>
    /// <param name="organizationId">Owning tenant. Must not be empty.</param>
    /// <param name="priceRuleId">The rule whose code was used. Must not be empty.</param>
    /// <param name="orderId">The order using it. Must not be empty.</param>
    /// <param name="code">The code as used.</param>
    /// <param name="customerReference">The buyer, or null when anonymous.</param>
    /// <param name="redeemedAt">When it was used.</param>
    /// <returns>The redemption, or a validation error.</returns>
    public static Result<PromoCodeRedemption> Redeem(
        Guid organizationId,
        Guid priceRuleId,
        Guid orderId,
        string? code,
        string? customerReference,
        DateTimeOffset redeemedAt)
    {
        if (organizationId == Guid.Empty || priceRuleId == Guid.Empty || orderId == Guid.Empty)
        {
            return Result<PromoCodeRedemption>.Failure(PricingErrors.RedemptionIncomplete);
        }

        var trimmedCode = code?.Trim();
        if (string.IsNullOrEmpty(trimmedCode) || trimmedCode.Length > 64)
        {
            return Result<PromoCodeRedemption>.Failure(PricingErrors.RedemptionIncomplete);
        }

        var trimmedCustomer = customerReference?.Trim();

        return Result<PromoCodeRedemption>.Success(new PromoCodeRedemption(
            RoutedId.CreateBeside(priceRuleId),
            organizationId,
            priceRuleId,
            orderId,
            trimmedCode.ToUpperInvariant(),
            string.IsNullOrEmpty(trimmedCustomer) ? null : trimmedCustomer,
            redeemedAt.ToUniversalTime()));
    }

    /// <summary>Gives the use back to the campaign.</summary>
    /// <param name="at">When it was returned.</param>
    /// <returns>Success. Idempotent.</returns>
    /// <remarks>
    /// Called when an order is voided, not when it is refunded. The row is kept either way: the
    /// trail of what happened is the point, and deleting it would make a returned use
    /// indistinguishable from one that never occurred.
    /// </remarks>
    public Result Return(DateTimeOffset at)
    {
        ReturnedAt ??= at.ToUniversalTime();

        return Result.Success();
    }
}
