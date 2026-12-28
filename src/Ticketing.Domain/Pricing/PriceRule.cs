using Ticketing.Domain.Common;

namespace Ticketing.Domain.Pricing;

/// <summary>What a configured rule does to a price.</summary>
/// <remarks>
/// Deliberately a small closed set. Spec section 7 says new pricing <em>behaviour</em> arrives as a
/// new <see cref="IPriceRule"/> class, so this enum covers the shapes an administrator can
/// configure without a deployment, not everything the engine can ever express.
/// </remarks>
public enum PriceRuleKind
{
    /// <summary>Reduce or increase by a percentage of the running price.</summary>
    Percentage = 1,

    /// <summary>Reduce or increase by a fixed amount per unit.</summary>
    FixedAmount = 2,

    /// <summary>Replace the running price with a fixed amount per unit.</summary>
    Override = 3,
}

/// <summary>
/// An administrator-configured pricing rule, stored per product
/// (docs/design/phase1.md sections 7 and 12).
/// </summary>
/// <remarks>
/// <para>
/// Configuration, not behaviour. This row says "20% off, at the date stage, for slots starting
/// before March"; <see cref="ToPriceRule"/> turns it into the <see cref="IPriceRule"/> the engine
/// runs. Keeping the two apart is what lets an operator change a discount without a deployment
/// while still keeping the engine a pure function of its inputs.
/// </para>
/// <para>
/// A rule is never edited in place in a way that changes a completed order: prices are frozen onto
/// <c>OrderLine</c> at checkout (invariant 4), so editing or deleting a rule affects future quotes
/// only.
/// </para>
/// </remarks>
public sealed class PriceRule : AggregateRoot
{
    /// <summary>Longest a rule's display label may be.</summary>
    public const int MaxLabelLength = 100;

    private PriceRule(
        Guid id,
        Guid organizationId,
        Guid productId,
        string label,
        PricingStage stage,
        PriceRuleKind kind,
        decimal value,
        string? currencyCode,
        int priority,
        bool isStackable) : base(id)
    {
        OrganizationId = organizationId;
        ProductId = productId;
        Label = label;
        Stage = stage;
        Kind = kind;
        Value = value;
        CurrencyCode = currencyCode;
        Priority = priority;
        IsStackable = isStackable;
        IsActive = true;
    }

    private PriceRule()
    {
    }

    /// <summary>Owning tenant. Enforced by an EF Core global query filter.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>The product this rule prices.</summary>
    public Guid ProductId { get; private set; }

    /// <summary>What the buyer sees in the breakdown, e.g. "Early bird".</summary>
    public string Label { get; private set; } = string.Empty;

    /// <summary>Which stage this rule runs in.</summary>
    public PricingStage Stage { get; private set; }

    /// <summary>What it does to the price.</summary>
    public PriceRuleKind Kind { get; private set; }

    /// <summary>
    /// A percentage for <see cref="PriceRuleKind.Percentage"/>, otherwise an amount. Negative
    /// reduces the price.
    /// </summary>
    public decimal Value { get; private set; }

    /// <summary>
    /// The currency of <see cref="Value"/> for amount-based kinds, or null for a percentage.
    /// </summary>
    /// <remarks>
    /// Stored so a fixed discount cannot be silently applied to a basket in another currency: a
    /// "5 off" rule authored in USD is not 5 off in JPY.
    /// </remarks>
    public string? CurrencyCode { get; private set; }

    /// <summary>Order within the stage. Lower runs first.</summary>
    public int Priority { get; private set; }

    /// <summary>Whether later rules in the same stage may also apply.</summary>
    public bool IsStackable { get; private set; }

    /// <summary>Whether this rule is in force.</summary>
    public bool IsActive { get; private set; }

    /// <summary>Earliest quote time this rule applies to, or null for no lower bound.</summary>
    public DateTimeOffset? ValidFrom { get; private set; }

    /// <summary>Latest quote time this rule applies to, exclusive, or null for no upper bound.</summary>
    public DateTimeOffset? ValidUntil { get; private set; }

    /// <summary>Only applies to slots starting at or after this, or null for any.</summary>
    public DateTimeOffset? SlotStartsFrom { get; private set; }

    /// <summary>Only applies to slots starting before this, or null for any.</summary>
    public DateTimeOffset? SlotStartsBefore { get; private set; }

    /// <summary>Only applies to this channel, or null for every channel.</summary>
    public Guid? ChannelId { get; private set; }

    /// <summary>Only applies to this ticket type, or null for every ticket type.</summary>
    public Guid? TicketTypeId { get; private set; }

    /// <summary>Smallest basket quantity this rule applies at, or null for any.</summary>
    public int? MinimumQuantity { get; private set; }

    /// <summary>The promotional code that activates this rule, or null if it needs none.</summary>
    public string? PromoCode { get; private set; }

    /// <summary>
    /// How many times this rule's code may be used in total, or null for unlimited.
    /// </summary>
    /// <remarks>
    /// Spec section 7: "Promo-code use counts are incremented with the same atomic conditional
    /// update as inventory, so a 100-use code can't be used 101 times." The counter below is
    /// consumed by exactly that kind of statement, in the order's transaction.
    /// </remarks>
    public int? TotalUseLimit { get; private set; }

    /// <summary>How many times one buyer may use it, or null for unlimited.</summary>
    /// <remarks>
    /// Counted from the redemption rows rather than from a counter, because "how many times has
    /// <em>this</em> buyer used it" is a set-membership question and a single integer cannot
    /// answer it.
    /// </remarks>
    public int? PerCustomerLimit { get; private set; }

    /// <summary>How many times the code has been used.</summary>
    /// <remarks>
    /// Only ever changed by the conditional update that consumes a use. There is no method here
    /// to increment it, for the same reason <c>InventoryPool</c> has none: a read-check-write in
    /// C# would let a 100-use code be used 101 times under concurrency.
    /// </remarks>
    public int TotalUses { get; private set; }

    /// <summary>Creates a rule.</summary>
    /// <param name="organizationId">Owning tenant. Must not be empty.</param>
    /// <param name="productId">Owning product. Must not be empty.</param>
    /// <param name="label">Display label. Required, at most 100 characters.</param>
    /// <param name="stage">Which stage it runs in.</param>
    /// <param name="kind">What it does.</param>
    /// <param name="value">Percentage or amount.</param>
    /// <param name="currencyCode">Currency for amount-based kinds; must be null for percentages.</param>
    /// <param name="priority">Order within the stage.</param>
    /// <param name="isStackable">Whether later rules in the stage may also apply.</param>
    /// <returns>The rule, or a validation error.</returns>
    public static Result<PriceRule> Create(
        Guid organizationId,
        Guid productId,
        string? label,
        PricingStage stage,
        PriceRuleKind kind,
        decimal value,
        string? currencyCode,
        int priority = 0,
        bool isStackable = false)
    {
        if (organizationId == Guid.Empty || productId == Guid.Empty)
        {
            return Result<PriceRule>.Failure(PricingErrors.RuleInvalid);
        }

        var trimmedLabel = label?.Trim();
        if (string.IsNullOrEmpty(trimmedLabel) || trimmedLabel.Length > MaxLabelLength)
        {
            return Result<PriceRule>.Failure(PricingErrors.RuleInvalid);
        }

        if (!Enum.IsDefined(stage) || !Enum.IsDefined(kind))
        {
            return Result<PriceRule>.Failure(PricingErrors.RuleInvalid);
        }

        if (stage == PricingStage.BasePrice)
        {
            // Stage 1 is the ticket type's own price. A configured rule there would be a second,
            // competing source of truth for what a ticket costs.
            return Result<PriceRule>.Failure(PricingErrors.RuleInvalid);
        }

        var validated = ValidateValue(kind, value, currencyCode);
        if (validated.IsFailure)
        {
            return Result<PriceRule>.Failure(validated.Error);
        }

        return Result<PriceRule>.Success(new PriceRule(
            RoutedId.CreateBeside(productId),
            organizationId,
            productId,
            trimmedLabel,
            stage,
            kind,
            value,
            kind == PriceRuleKind.Percentage ? null : currencyCode?.Trim().ToUpperInvariant(),
            priority,
            isStackable));
    }

    /// <summary>Narrows when and to what this rule applies.</summary>
    /// <param name="validFrom">Earliest quote time, or null.</param>
    /// <param name="validUntil">Latest quote time, exclusive, or null.</param>
    /// <param name="slotStartsFrom">Earliest slot start, or null.</param>
    /// <param name="slotStartsBefore">Latest slot start, exclusive, or null.</param>
    /// <param name="channelId">Channel, or null for all.</param>
    /// <param name="ticketTypeId">Ticket type, or null for all.</param>
    /// <param name="minimumQuantity">Smallest basket quantity, or null.</param>
    /// <param name="promoCode">Activating promo code, or null.</param>
    /// <param name="totalUseLimit">Total uses allowed, or null for unlimited.</param>
    /// <param name="perCustomerLimit">Uses allowed per buyer, or null for unlimited.</param>
    /// <returns>Success, or a validation error.</returns>
    public Result Restrict(
        DateTimeOffset? validFrom = null,
        DateTimeOffset? validUntil = null,
        DateTimeOffset? slotStartsFrom = null,
        DateTimeOffset? slotStartsBefore = null,
        Guid? channelId = null,
        Guid? ticketTypeId = null,
        int? minimumQuantity = null,
        string? promoCode = null,
        int? totalUseLimit = null,
        int? perCustomerLimit = null)
    {
        if (validFrom is { } from && validUntil is { } until && until <= from)
        {
            return Result.Failure(PricingErrors.RuleInvalid);
        }

        if (slotStartsFrom is { } slotFrom
            && slotStartsBefore is { } slotBefore
            && slotBefore <= slotFrom)
        {
            return Result.Failure(PricingErrors.RuleInvalid);
        }

        if (minimumQuantity is { } quantity && quantity < 1)
        {
            return Result.Failure(PricingErrors.RuleInvalid);
        }

        var trimmedCode = promoCode?.Trim();
        if (trimmedCode is { Length: > 64 })
        {
            return Result.Failure(PricingErrors.RuleInvalid);
        }

        if (totalUseLimit is < 1 || perCustomerLimit is < 1)
        {
            return Result.Failure(PricingErrors.RuleInvalid);
        }

        if ((totalUseLimit is not null || perCustomerLimit is not null)
            && string.IsNullOrEmpty(trimmedCode))
        {
            // Use limits only mean something for a code. A limit on an unconditional rule would
            // silently cap how many orders the rule applies to at all, which nobody configuring a
            // discount intends.
            return Result.Failure(PricingErrors.RuleInvalid);
        }

        ValidFrom = validFrom?.ToUniversalTime();
        ValidUntil = validUntil?.ToUniversalTime();
        SlotStartsFrom = slotStartsFrom?.ToUniversalTime();
        SlotStartsBefore = slotStartsBefore?.ToUniversalTime();
        ChannelId = channelId;
        TicketTypeId = ticketTypeId;
        MinimumQuantity = minimumQuantity;
        TotalUseLimit = totalUseLimit;
        PerCustomerLimit = perCustomerLimit;

        // Uppercased so codes are matched case-insensitively without the engine having to care.
        PromoCode = string.IsNullOrEmpty(trimmedCode) ? null : trimmedCode.ToUpperInvariant();

        return Result.Success();
    }

    /// <summary>Changes what this rule does.</summary>
    /// <param name="label">New display label.</param>
    /// <param name="value">New percentage or amount.</param>
    /// <param name="priority">New order within the stage.</param>
    /// <param name="isStackable">Whether later rules in the stage may also apply.</param>
    /// <returns>Success, or a validation error.</returns>
    /// <remarks>
    /// Stage and kind are not editable. Changing either turns the rule into a different rule, and
    /// the audit trail should show that as a deletion and a creation rather than an edit.
    /// </remarks>
    public Result Update(string? label, decimal value, int priority, bool isStackable)
    {
        var trimmedLabel = label?.Trim();
        if (string.IsNullOrEmpty(trimmedLabel) || trimmedLabel.Length > MaxLabelLength)
        {
            return Result.Failure(PricingErrors.RuleInvalid);
        }

        var validated = ValidateValue(Kind, value, CurrencyCode);
        if (validated.IsFailure)
        {
            return validated;
        }

        Label = trimmedLabel;
        Value = value;
        Priority = priority;
        IsStackable = isStackable;

        return Result.Success();
    }

    /// <summary>Takes the rule out of force without deleting it.</summary>
    /// <returns>Success. Idempotent.</returns>
    public Result Deactivate()
    {
        IsActive = false;

        return Result.Success();
    }

    /// <summary>Puts the rule back in force.</summary>
    /// <returns>Success. Idempotent.</returns>
    public Result Activate()
    {
        IsActive = true;

        return Result.Success();
    }

    /// <summary>Whether this rule's code still has uses left.</summary>
    /// <param name="customerUses">How many times this buyer has already used it.</param>
    /// <returns>True when a quote may still show it.</returns>
    /// <remarks>
    /// Advisory, like reading availability. It stops an exhausted code appearing to apply in a
    /// quote; the conditional update at checkout is the authority, and a buyer may still be told
    /// at checkout that the code ran out while they were deciding.
    /// </remarks>
    public bool HasUsesRemaining(int customerUses) =>
        (TotalUseLimit is not { } total || TotalUses < total)
        && (PerCustomerLimit is not { } perCustomer || customerUses < perCustomer);

    /// <summary>Turns this configuration into a rule the engine can run.</summary>
    /// <returns>The executable rule.</returns>
    public IPriceRule ToPriceRule() => new ConfiguredPriceRule(this);

    private static Result ValidateValue(PriceRuleKind kind, decimal value, string? currencyCode)
    {
        if (kind == PriceRuleKind.Percentage)
        {
            // Beyond -100% a discount would start paying the buyer. The engine refuses a negative
            // line anyway, but catching it here tells the administrator at configuration time
            // rather than at the first quote.
            if (value is < -100m or > 1000m)
            {
                return Result.Failure(PricingErrors.RuleInvalid);
            }

            if (currencyCode is not null)
            {
                return Result.Failure(PricingErrors.RuleInvalid);
            }

            return Result.Success();
        }

        if (Currency.FromCode(currencyCode).IsFailure)
        {
            return Result.Failure(PricingErrors.RuleInvalid);
        }

        if (kind == PriceRuleKind.Override && value < 0m)
        {
            return Result.Failure(PricingErrors.RuleInvalid);
        }

        return Result.Success();
    }
}
