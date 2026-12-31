using System.ComponentModel.DataAnnotations;
using Ticketing.Application.Common;
using Ticketing.Contracts;
using Ticketing.Domain.Pricing;

namespace Ticketing.Application.Pricing;

/// <summary>One line of a basket to be quoted.</summary>
/// <param name="SlotId">The slot.</param>
/// <param name="TicketTypeId">The admission category.</param>
/// <param name="Quantity">How many units.</param>
/// <remarks>
/// Validation attributes sit on the constructor parameters, not on the generated properties.
/// ASP.NET Core 10 throws at request time for a record whose validation metadata targets the
/// property instead, because the parameter is what it binds and validates.
/// </remarks>
public sealed record QuoteLineRequest(
    [Required] Guid SlotId,
    [Required] Guid TicketTypeId,
    [Range(1, 100)] int Quantity);

/// <summary>Request to price a basket without holding inventory.</summary>
/// <param name="Lines">The basket. At least one line.</param>
/// <param name="PromoCode">A promotional code to apply, if any.</param>
/// <param name="CustomerReference">
/// An opaque buyer reference, for per-customer promo limits. Optional.
/// </param>
/// <remarks>
/// Note what is not here: the channel. It comes from the token, never the request, so a client
/// cannot quote at a partner's net rate by asking (invariant 7).
/// </remarks>
public sealed record QuoteRequest(
    IReadOnlyList<QuoteLineRequest> Lines,
    string? PromoCode = null,
    string? CustomerReference = null);

/// <summary>One component of a quoted line's breakdown.</summary>
/// <param name="Stage">Which pricing stage produced it.</param>
/// <param name="Label">What the buyer sees.</param>
/// <param name="Amount">Its per-unit contribution. Negative for a discount.</param>
public sealed record PriceComponentResponse(PricingStage Stage, string Label, MoneyDto Amount);

/// <summary>One quoted basket line.</summary>
/// <param name="SlotId">The slot.</param>
/// <param name="TicketTypeId">The admission category.</param>
/// <param name="Quantity">How many units.</param>
/// <param name="UnitPrice">What one unit costs, every component summed.</param>
/// <param name="LineTotal">The unit price times the quantity.</param>
/// <param name="Breakdown">What each stage contributed, in the order they ran.</param>
public sealed record QuoteLineResponse(
    Guid SlotId,
    Guid TicketTypeId,
    int Quantity,
    MoneyDto UnitPrice,
    MoneyDto LineTotal,
    IReadOnlyList<PriceComponentResponse> Breakdown);

/// <summary>A priced basket.</summary>
/// <param name="Lines">Each line with its breakdown.</param>
/// <param name="Total">The order total: the sum of the lines' totals.</param>
/// <param name="TaxSource">
/// Where the tax figures came from. Surfaced so a reconciler, and an operator reading one order,
/// can tell a tax-service figure from a configured-rate fallback (ADR 0005).
/// </param>
/// <param name="QuotedAt">When the quote was made, in UTC.</param>
/// <remarks>
/// A quote is not a promise. Checkout prices the basket again and refuses with
/// <c>409 PRICE_CHANGED</c> if the total has moved, rather than silently charging the new figure
/// (spec section 7).
/// </remarks>
public sealed record QuoteResponse(
    IReadOnlyList<QuoteLineResponse> Lines,
    MoneyDto Total,
    TaxSource? TaxSource,
    DateTimeOffset QuotedAt);

/// <summary>Request to create a pricing rule on a product.</summary>
/// <param name="Label">What the buyer sees in the breakdown.</param>
/// <param name="Stage">Which stage it runs in. Stage 1 (base price) is not configurable.</param>
/// <param name="Kind">Percentage, FixedAmount or Override.</param>
/// <param name="Value">A percentage, or an amount. Negative reduces the price.</param>
/// <param name="Currency">Currency for amount-based kinds. Must be omitted for a percentage.</param>
/// <param name="Priority">Order within the stage. Lower runs first.</param>
/// <param name="IsStackable">Whether later rules in the stage may also apply.</param>
/// <param name="ValidFrom">Earliest quote time this applies to.</param>
/// <param name="ValidUntil">Latest quote time, exclusive.</param>
/// <param name="SlotStartsFrom">Only slots starting at or after this.</param>
/// <param name="SlotStartsBefore">Only slots starting before this.</param>
/// <param name="ChannelId">Only this channel.</param>
/// <param name="TicketTypeId">Only this ticket type.</param>
/// <param name="MinimumQuantity">Only baskets of at least this many units.</param>
/// <param name="PromoCode">The code that activates this rule.</param>
public sealed record CreatePriceRuleRequest(
    string? Label,
    PricingStage Stage,
    PriceRuleKind Kind,
    decimal Value,
    string? Currency = null,
    int Priority = 0,
    bool IsStackable = false,
    DateTimeOffset? ValidFrom = null,
    DateTimeOffset? ValidUntil = null,
    DateTimeOffset? SlotStartsFrom = null,
    DateTimeOffset? SlotStartsBefore = null,
    Guid? ChannelId = null,
    Guid? TicketTypeId = null,
    int? MinimumQuantity = null,
    string? PromoCode = null);

/// <summary>Request to change what a pricing rule does.</summary>
/// <param name="Label">New display label.</param>
/// <param name="Value">New percentage or amount.</param>
/// <param name="Priority">New order within the stage.</param>
/// <param name="IsStackable">Whether later rules in the stage may also apply.</param>
/// <param name="IsActive">Whether the rule is in force.</param>
/// <remarks>
/// Stage and kind are not editable: changing either makes it a different rule, which the audit
/// trail should show as a deletion and a creation rather than an edit.
/// </remarks>
public sealed record UpdatePriceRuleRequest(
    string? Label,
    decimal Value,
    int Priority,
    bool IsStackable,
    bool IsActive);

/// <summary>A pricing rule as returned by the API.</summary>
/// <param name="Id">Identity.</param>
/// <param name="ProductId">The product it prices.</param>
/// <param name="Label">What the buyer sees.</param>
/// <param name="Stage">Which stage it runs in.</param>
/// <param name="Kind">What it does.</param>
/// <param name="Value">Percentage or amount.</param>
/// <param name="Currency">Currency for amount-based kinds.</param>
/// <param name="Priority">Order within the stage.</param>
/// <param name="IsStackable">Whether later rules in the stage may also apply.</param>
/// <param name="IsActive">Whether it is in force.</param>
/// <param name="ValidFrom">Earliest quote time it applies to.</param>
/// <param name="ValidUntil">Latest quote time, exclusive.</param>
/// <param name="SlotStartsFrom">Only slots starting at or after this.</param>
/// <param name="SlotStartsBefore">Only slots starting before this.</param>
/// <param name="ChannelId">Only this channel.</param>
/// <param name="TicketTypeId">Only this ticket type.</param>
/// <param name="MinimumQuantity">Only baskets of at least this many units.</param>
/// <param name="PromoCode">The code that activates it.</param>
/// <param name="ETag">Concurrency token. Send it back in <c>If-Match</c> on updates.</param>
public sealed record PriceRuleResponse(
    Guid Id,
    Guid ProductId,
    string Label,
    PricingStage Stage,
    PriceRuleKind Kind,
    decimal Value,
    string? Currency,
    int Priority,
    bool IsStackable,
    bool IsActive,
    DateTimeOffset? ValidFrom,
    DateTimeOffset? ValidUntil,
    DateTimeOffset? SlotStartsFrom,
    DateTimeOffset? SlotStartsBefore,
    Guid? ChannelId,
    Guid? TicketTypeId,
    int? MinimumQuantity,
    string? PromoCode,
    string ETag);
