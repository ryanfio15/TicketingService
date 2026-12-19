using Ticketing.Domain.Common;

namespace Ticketing.Domain.Pricing;

/// <summary>
/// Runs a <see cref="PriceRule"/>'s stored configuration as an <see cref="IPriceRule"/>.
/// </summary>
/// <param name="rule">The configured rule.</param>
/// <remarks>
/// The adapter between configuration and behaviour. It is the only place that knows how a
/// <see cref="PriceRuleKind"/> turns into money, which keeps the arithmetic in one testable spot
/// instead of spread across the engine and the entity.
/// </remarks>
internal sealed class ConfiguredPriceRule(PriceRule rule) : IPriceRule
{
    /// <inheritdoc />
    public PricingStage Stage => rule.Stage;

    /// <inheritdoc />
    public int Priority => rule.Priority;

    /// <inheritdoc />
    public bool IsStackable => rule.IsStackable;

    /// <inheritdoc />
    public bool AppliesTo(PricingContext context, LineItem line)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(line);

        if (!rule.IsActive)
        {
            return false;
        }

        // Validity is judged against the quote's own AsOf, never a live clock, so re-pricing the
        // same context tomorrow gives the same answer. Half-open, like every other window here.
        if (rule.ValidFrom is { } from && context.AsOf < from)
        {
            return false;
        }

        if (rule.ValidUntil is { } until && context.AsOf >= until)
        {
            return false;
        }

        if (rule.ChannelId is { } channelId && context.ChannelId != channelId)
        {
            return false;
        }

        if (rule.TicketTypeId is { } ticketTypeId && line.TicketTypeId != ticketTypeId)
        {
            return false;
        }

        if (rule.MinimumQuantity is { } minimum && context.TotalQuantity < minimum)
        {
            return false;
        }

        // A rule with a promo code is inert until the buyer supplies it. Compared ordinally
        // against the uppercased stored value, which Restrict normalised on the way in.
        if (rule.PromoCode is { } code
            && !string.Equals(context.PromoCode?.Trim().ToUpperInvariant(), code, StringComparison.Ordinal))
        {
            return false;
        }

        // An amount-based rule authored in one currency must not be applied to a basket in
        // another: "5 off" in USD is not 5 off in JPY.
        if (rule.CurrencyCode is { } ruleCurrency
            && !string.Equals(ruleCurrency, context.Currency.Code, StringComparison.Ordinal))
        {
            return false;
        }

        return AppliesToSlot(context, line);
    }

    /// <inheritdoc />
    public LineItem Apply(PricingContext context, LineItem line)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(line);

        var running = line.SubtotalBefore(rule.Stage);

        var amount = rule.Kind switch
        {
            // A percentage of the running price, not of the base price. A 10% fee on a discounted
            // basket is 10% of what the buyer actually pays.
            PriceRuleKind.Percentage => running.Amount * rule.Value / 100m,

            PriceRuleKind.FixedAmount => rule.Value,

            // An override replaces the running price, so its component is the difference needed to
            // land on the target. Expressed as a delta rather than by rewriting earlier components
            // so the breakdown still shows what was overridden and by how much.
            PriceRuleKind.Override => rule.Value - running.Amount,

            _ => 0m,
        };

        return line.With(new PriceComponent(
            rule.Stage,
            rule.Label,
            Money.Of(context.Currency.Round(amount), context.Currency)));
    }

    private bool AppliesToSlot(PricingContext context, LineItem line)
    {
        if (rule.SlotStartsFrom is null && rule.SlotStartsBefore is null)
        {
            return true;
        }

        // Date rules are about when the slot runs, not when it was bought: "early bird" is early
        // relative to the event. The basket carries the start, so the engine stays database-free.
        DateTimeOffset? startsAt = null;
        foreach (var entry in context.Entries)
        {
            if (entry.SlotId == line.SlotId)
            {
                startsAt = entry.SlotStartsAt;
                break;
            }
        }

        if (startsAt is not { } start)
        {
            return false;
        }

        if (rule.SlotStartsFrom is { } slotFrom && start < slotFrom)
        {
            return false;
        }

        return rule.SlotStartsBefore is not { } slotBefore || start < slotBefore;
    }
}
