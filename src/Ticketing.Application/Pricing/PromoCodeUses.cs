using Ticketing.Application.Abstractions;
using Ticketing.Application.Catalog.Slots;

namespace Ticketing.Application.Pricing;

/// <summary>Takes and returns an order's uses of limited promo codes, for events on one shard.</summary>
/// <param name="slots">Finds the product whose rules apply.</param>
/// <param name="priceRules">Pricing rules, to find the codes with a limit.</param>
/// <param name="promoCodes">Use counts.</param>
/// <param name="tenantContext">The organization the caller acts for.</param>
/// <param name="timeProvider">The clock.</param>
public sealed class PromoCodeUses(
    ISlotRepository slots,
    IPriceRuleRepository priceRules,
    IPromoCodeStore promoCodes,
    ITenantContext tenantContext,
    TimeProvider timeProvider)
{
    /// <summary>Takes one use of every limited code on the events' products.</summary>
    /// <param name="slotIds">Slots in the order. All on the current shard.</param>
    /// <param name="orderId">The order, which makes a repeat take nothing more.</param>
    /// <param name="customerReference">The buyer, for limits per customer.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>False when a code ran out.</returns>
    /// <remarks>
    /// The code is read from the rules rather than from the request, so a client cannot consume a use for
    /// a code the pricing engine did not actually apply. A product with no limited code takes nothing.
    /// </remarks>
    public async Task<bool> TryTakeAsync(
        IReadOnlyCollection<Guid> slotIds,
        Guid orderId,
        string? customerReference,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(slotIds);

        var products = new HashSet<Guid>();

        foreach (var slotId in slotIds.Distinct())
        {
            var slot = await slots.GetAsync(slotId, cancellationToken).ConfigureAwait(false);

            if (slot is null || !products.Add(slot.ProductId))
            {
                continue;
            }

            var configured = await priceRules
                .ListActiveAsync(slot.ProductId, cancellationToken)
                .ConfigureAwait(false);

            foreach (var rule in configured)
            {
                if (rule.PromoCode is null
                    || (rule.TotalUseLimit is null && rule.PerCustomerLimit is null))
                {
                    continue;
                }

                var taken = await promoCodes
                    .TryConsumeAsync(
                        rule.Id,
                        orderId,
                        rule.PromoCode,
                        customerReference,
                        timeProvider.GetUtcNow(),
                        cancellationToken)
                    .ConfigureAwait(false);

                if (!taken)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>Gives back what an order took here.</summary>
    /// <param name="orderId">The order.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>How many uses were given back.</returns>
    public Task<int> ReturnAsync(Guid orderId, CancellationToken cancellationToken) =>
        promoCodes.ReturnForOrderAsync(
            orderId, tenantContext.OrganizationId, timeProvider.GetUtcNow(), cancellationToken);
}
