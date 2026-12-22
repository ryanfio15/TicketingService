namespace Ticketing.Application.Pricing;

/// <summary>
/// Consumes and returns promotional-code uses (docs/design/phase1.md section 7).
/// </summary>
/// <remarks>
/// <para>
/// Spec section 7: "Promo-code use counts are incremented with the same atomic conditional update
/// as inventory, so a 100-use code can't be used 101 times." That sentence is the whole design —
/// a read-then-write would fail under exactly the traffic a promo code attracts, which is a great
/// many people trying the same code in the same few minutes.
/// </para>
/// <para>
/// Separate from <see cref="IPriceRuleRepository"/> because this is a write on the checkout path
/// and that is administrative CRUD. Mixing them would make it easy to reach for EF where the
/// conditional statement is required.
/// </para>
/// </remarks>
public interface IPromoCodeStore
{
    /// <summary>Counts how many times one buyer has used a code.</summary>
    /// <param name="priceRuleId">The rule whose code it is.</param>
    /// <param name="customerReference">The buyer, or null when anonymous.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Uses that have not been returned.</returns>
    /// <remarks>
    /// Advisory, for the quote path: it stops an exhausted code appearing to apply. The
    /// conditional consume is the authority.
    /// </remarks>
    Task<int> CountCustomerUsesAsync(
        Guid priceRuleId,
        string? customerReference,
        CancellationToken cancellationToken);

    /// <summary>Takes one use of a code for an order.</summary>
    /// <param name="priceRuleId">The rule whose code is being used.</param>
    /// <param name="orderId">The order using it.</param>
    /// <param name="code">The code as used.</param>
    /// <param name="customerReference">The buyer, or null when anonymous.</param>
    /// <param name="asOf">When the use happens.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// True when this call took a use. False when the code is exhausted, or when the buyer has
    /// reached their own limit.
    /// </returns>
    /// <remarks>
    /// Idempotent per order: a retried checkout takes one use, not two, because the redemption
    /// row is unique on <c>(PriceRuleId, OrderId)</c> and a repeat is recognised rather than
    /// counted again.
    /// </remarks>
    Task<bool> TryConsumeAsync(
        Guid priceRuleId,
        Guid orderId,
        string code,
        string? customerReference,
        DateTimeOffset asOf,
        CancellationToken cancellationToken);

    /// <summary>Gives a use back to the campaign.</summary>
    /// <param name="orderId">The order whose use is being returned.</param>
    /// <param name="organizationId">The owning tenant, from the order or ticket being voided.</param>
    /// <param name="asOf">When it is returned.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>How many uses were returned.</returns>
    /// <remarks>
    /// <para>
    /// Called when an order is voided, not when it is refunded (maintainer's decision): a void
    /// means the sale never really happened, while a refund means the code was used and the buyer
    /// changed their mind.
    /// </para>
    /// <para>
    /// The organization is a parameter rather than the ambient tenant because the slot-cancellation
    /// job voids tickets with no tenant at all: bound to the ambient one, the statement would match
    /// zero rows and silently return nothing, and an undercounted campaign has no symptom anyone
    /// would notice (ADR 0007). It always comes from an entity the caller already loaded.
    /// </para>
    /// </remarks>
    Task<int> ReturnForOrderAsync(
        Guid orderId,
        Guid organizationId,
        DateTimeOffset asOf,
        CancellationToken cancellationToken);
}
