using Ticketing.Domain.Channels;

namespace Ticketing.Application.Channels;

/// <summary>
/// What the selling paths need to know about the channel a caller is confined to.
/// </summary>
/// <remarks>
/// A read model rather than the <see cref="Channel"/> aggregate itself. The callers are the cart
/// and checkout paths in another module, and CLAUDE.md lets a module reach another only through
/// its application service — handing over a tracked aggregate would also hand over its mutators,
/// so a cart could suspend a channel.
/// </remarks>
/// <param name="ChannelId">Identity, from the caller's <c>channel_id</c> claim.</param>
/// <param name="Code">Stable short identifier, used in reports.</param>
/// <param name="Type">What kind of route to market this is.</param>
/// <param name="Status">Whether the channel may open new carts.</param>
/// <param name="PaymentMode">Who collects the buyer's money.</param>
/// <param name="CatalogMode">How the sellable catalogue is decided.</param>
/// <param name="CatalogProductIds">Products listed against the channel.</param>
/// <param name="SalesWindowOffsetMinutes">Minutes before a slot that this channel stops selling.</param>
/// <param name="MaxTicketsPerOrder">Per-order admission cap, or null for none.</param>
/// <param name="HoldMinutesOverride">Hold duration override, or null to use the product's.</param>
/// <param name="RateLimitTier">Named rate-limit tier, or null for the section 5 defaults.</param>
/// <param name="PartnerId">The partner selling through this channel, or null if first-party.</param>
public sealed record ChannelPolicy(
    Guid ChannelId,
    string Code,
    ChannelType Type,
    ChannelStatus Status,
    ChannelPaymentMode PaymentMode,
    ChannelCatalogMode CatalogMode,
    IReadOnlyCollection<Guid> CatalogProductIds,
    int SalesWindowOffsetMinutes,
    int? MaxTicketsPerOrder,
    int? HoldMinutesOverride,
    string? RateLimitTier,
    Guid? PartnerId)
{
    /// <summary>Whether the channel may open new carts.</summary>
    public bool IsActive => Status == ChannelStatus.Active;

    /// <summary>Whether every sale on this channel must come to zero (spec section 8).</summary>
    public bool IsComplimentary => Type == ChannelType.Internal;

    /// <summary>Whether this channel may sell the given product.</summary>
    /// <param name="productId">The product being added to a basket.</param>
    /// <returns>True when the product is within the channel's catalogue.</returns>
    public bool MaySell(Guid productId) => CatalogMode == ChannelCatalogMode.AllProducts
        || CatalogProductIds.Contains(productId);

    /// <summary>Whether this channel may still sell a slot starting at the given time.</summary>
    /// <param name="slotStartsAt">When the slot starts.</param>
    /// <param name="now">The current instant.</param>
    /// <returns>True when the channel's own sales window is still open.</returns>
    public bool IsWithinSalesWindow(DateTimeOffset slotStartsAt, DateTimeOffset now) =>
        now <= slotStartsAt.AddMinutes(-SalesWindowOffsetMinutes);
}
