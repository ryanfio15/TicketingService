using Ticketing.Domain.Channels;

namespace Ticketing.Application.Channels;

/// <summary>Request to create a channel.</summary>
/// <param name="Name">Display name. Required, at most 200 characters.</param>
/// <param name="Code">
/// Stable short identifier, unique in the organization and used in reports. Upper-cased.
/// </param>
/// <param name="Type">What kind of route to market this is.</param>
/// <param name="PaymentMode">
/// Who collects the buyer's money. Defaults to <see cref="ChannelPaymentMode.Collected"/>.
/// </param>
/// <param name="CatalogMode">
/// How the sellable catalogue is decided. Null defaults to
/// <see cref="ChannelCatalogMode.ListedOnly"/> for a partner channel and
/// <see cref="ChannelCatalogMode.AllProducts"/> for a first-party one.
/// </param>
/// <param name="SalesWindowOffsetMinutes">Minutes before a slot that this channel stops selling.</param>
/// <param name="MaxTicketsPerOrder">Per-order admission cap, or null for none.</param>
/// <param name="HoldMinutesOverride">Hold duration override, or null to use the product's.</param>
/// <param name="RateLimitTier">Named rate-limit tier, or null for the section 5 defaults.</param>
/// <remarks>
/// <paramref name="Name"/> and <paramref name="Code"/> are deliberately not <c>[Required]</c>.
/// DataAnnotations would make a missing one a 400, where the error contract says a well-formed
/// request that breaks a business rule is a 422 — the same fix M5 made on the void reason. The
/// domain refuses them with <c>CHANNEL_NAME_REQUIRED</c> and <c>CHANNEL_CODE_REQUIRED</c>.
/// </remarks>
public sealed record CreateChannelRequest(
    string? Name,
    string? Code,
    ChannelType Type,
    ChannelPaymentMode PaymentMode = ChannelPaymentMode.Collected,
    ChannelCatalogMode? CatalogMode = null,
    int SalesWindowOffsetMinutes = 0,
    int? MaxTicketsPerOrder = null,
    int? HoldMinutesOverride = null,
    string? RateLimitTier = null);

/// <summary>Request to update a channel's name and selling settings.</summary>
/// <param name="Name">New display name.</param>
/// <param name="PaymentMode">Who collects the buyer's money.</param>
/// <param name="SalesWindowOffsetMinutes">Minutes before a slot that this channel stops selling.</param>
/// <param name="MaxTicketsPerOrder">Per-order admission cap, or null for none.</param>
/// <param name="HoldMinutesOverride">Hold duration override, or null to use the product's.</param>
/// <param name="RateLimitTier">Named rate-limit tier, or null for the section 5 defaults.</param>
/// <remarks>
/// The type and the code are absent deliberately: both appear in orders already placed and in
/// reports already run, so neither is an edit.
/// </remarks>
public sealed record UpdateChannelRequest(
    string? Name,
    ChannelPaymentMode PaymentMode,
    int SalesWindowOffsetMinutes,
    int? MaxTicketsPerOrder,
    int? HoldMinutesOverride,
    string? RateLimitTier);

/// <summary>Request to replace a channel's sellable catalogue.</summary>
/// <param name="CatalogMode">How the catalogue is decided.</param>
/// <param name="ProductIds">
/// Products the channel may sell. Must be empty unless the mode is
/// <see cref="ChannelCatalogMode.ListedOnly"/>. The whole set is replaced.
/// </param>
public sealed record SetChannelCatalogRequest(
    ChannelCatalogMode CatalogMode,
    IReadOnlyList<Guid>? ProductIds);

/// <summary>Request to link a channel to the partner that sells through it.</summary>
/// <param name="PartnerId">The partner. Must belong to the caller's organization.</param>
public sealed record SetChannelPartnerRequest(Guid PartnerId);

/// <summary>A channel as returned by the API.</summary>
/// <param name="Id">Identity. This is the value a token's <c>channel_id</c> claim carries.</param>
/// <param name="Name">Display name.</param>
/// <param name="Code">Stable short identifier.</param>
/// <param name="Type">What kind of route to market this is.</param>
/// <param name="Status">Whether the channel may open new carts.</param>
/// <param name="PaymentMode">Who collects the buyer's money.</param>
/// <param name="CatalogMode">How the sellable catalogue is decided.</param>
/// <param name="ProductIds">Products listed against the channel, empty under all-products mode.</param>
/// <param name="SalesWindowOffsetMinutes">Minutes before a slot that this channel stops selling.</param>
/// <param name="MaxTicketsPerOrder">Per-order admission cap, or null for none.</param>
/// <param name="HoldMinutesOverride">Hold duration override, or null to use the product's.</param>
/// <param name="RateLimitTier">Named rate-limit tier, or null for the section 5 defaults.</param>
/// <param name="PartnerId">The partner selling through this channel, or null if first-party.</param>
/// <param name="ETag">
/// Opaque concurrency token from the row version. Send it back in <c>If-Match</c> on updates.
/// </param>
public sealed record ChannelResponse(
    Guid Id,
    string Name,
    string Code,
    ChannelType Type,
    ChannelStatus Status,
    ChannelPaymentMode PaymentMode,
    ChannelCatalogMode CatalogMode,
    IReadOnlyList<Guid> ProductIds,
    int SalesWindowOffsetMinutes,
    int? MaxTicketsPerOrder,
    int? HoldMinutesOverride,
    string? RateLimitTier,
    Guid? PartnerId,
    string ETag);
