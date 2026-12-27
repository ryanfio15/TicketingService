using Ticketing.Domain.Common;

namespace Ticketing.Domain.Channels;

/// <summary>How a sale reached the organization (spec section 8).</summary>
public enum ChannelType
{
    /// <summary>First-party web store.</summary>
    Web = 1,

    /// <summary>First-party mobile application.</summary>
    Mobile = 2,

    /// <summary>Point of sale staffed by the organization.</summary>
    BoxOffice = 3,

    /// <summary>Unattended self-service terminal on site.</summary>
    Kiosk = 4,

    /// <summary>An external reseller or online travel agent.</summary>
    Partner = 5,

    /// <summary>Complimentary and staff admissions. Always zero-priced and audited.</summary>
    Internal = 6,
}

/// <summary>Whether a channel may still open new carts (spec section 8).</summary>
public enum ChannelStatus
{
    /// <summary>Selling normally.</summary>
    Active = 1,

    /// <summary>
    /// Barred from opening new carts. Admissions already sold through it stay valid.
    /// </summary>
    Suspended = 2,
}

/// <summary>Who collects the buyer's money on this channel (spec section 8).</summary>
public enum ChannelPaymentMode
{
    /// <summary>The buyer pays through our own gateway.</summary>
    Collected = 1,

    /// <summary>
    /// The partner collected the money and is invoiced through reconciliation.
    /// </summary>
    OnAccount = 2,
}

/// <summary>How a channel's sellable catalogue is decided (spec section 8).</summary>
public enum ChannelCatalogMode
{
    /// <summary>Every published product in the organization is sellable.</summary>
    AllProducts = 1,

    /// <summary>Only the products explicitly listed against the channel are sellable.</summary>
    ListedOnly = 2,
}

/// <summary>
/// A route to market. Every sale belongs to exactly one channel, and the channel is read from
/// the caller's token, never from a request body (spec section 8, invariant 7).
/// </summary>
/// <remarks>
/// The settings here are the ones spec section 8 makes per-channel. Two of them were already
/// built in earlier milestones and are deliberately not duplicated: dedicated inventory is the
/// M3 allotment on <c>InventoryPool</c>, and channel price overrides and partner net rates are
/// pricing stage 2, expressed as a <c>PriceRule</c> scoped to a channel. Restating either here
/// would give an operator two places to set one thing, and nothing to say which wins.
/// </remarks>
public sealed class Channel : AggregateRoot
{
    /// <summary>
    /// Longest sales-window offset a channel may configure, in minutes (28 days).
    /// </summary>
    /// <remarks>
    /// An offset is how far ahead of a slot the channel stops selling. A ceiling exists because
    /// an unbounded one silently closes the channel altogether: an offset longer than the
    /// booking horizon means no slot is ever sellable, which looks identical to a suspension
    /// nobody ordered.
    /// </remarks>
    public const int MaxSalesWindowOffsetMinutes = 28 * 24 * 60;

    private readonly List<ChannelCatalogEntry> _catalog = [];

    private Channel(
        Guid id,
        Guid organizationId,
        string name,
        string code,
        ChannelType type,
        ChannelPaymentMode paymentMode,
        ChannelCatalogMode catalogMode,
        int salesWindowOffsetMinutes,
        int? maxTicketsPerOrder,
        int? holdMinutesOverride,
        string? rateLimitTier) : base(id)
    {
        OrganizationId = organizationId;
        Name = name;
        Code = code;
        Type = type;
        PaymentMode = paymentMode;
        CatalogMode = catalogMode;
        SalesWindowOffsetMinutes = salesWindowOffsetMinutes;
        MaxTicketsPerOrder = maxTicketsPerOrder;
        HoldMinutesOverride = holdMinutesOverride;
        RateLimitTier = rateLimitTier;

        // A channel starts suspended. Spec section 12.6 makes activation the last step of
        // partner onboarding, after credentials and a webhook are in place; a channel that
        // sells the moment it is created cannot have that order enforced.
        Status = ChannelStatus.Suspended;
    }

    private Channel()
    {
    }

    /// <summary>Owning tenant. Enforced by an EF Core global query filter.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>Display name.</summary>
    public string Name { get; private set; } = string.Empty;

    /// <summary>
    /// Stable short identifier, unique within the organization, used in reports and statements.
    /// </summary>
    /// <remarks>
    /// Reports group by channel and are read by people, so they need something steadier than a
    /// GUID and more reliable than a display name an operator may retitle mid-period.
    /// </remarks>
    public string Code { get; private set; } = string.Empty;

    /// <summary>What kind of route to market this is.</summary>
    public ChannelType Type { get; private set; }

    /// <summary>Whether the channel may open new carts.</summary>
    public ChannelStatus Status { get; private set; }

    /// <summary>Who collects the buyer's money.</summary>
    public ChannelPaymentMode PaymentMode { get; private set; }

    /// <summary>How this channel's sellable catalogue is decided.</summary>
    public ChannelCatalogMode CatalogMode { get; private set; }

    /// <summary>
    /// How many minutes before a slot starts this channel stops selling it. Zero sells right up
    /// to the slot's own sales window.
    /// </summary>
    public int SalesWindowOffsetMinutes { get; private set; }

    /// <summary>
    /// Most admissions one order may contain on this channel, or null to leave the product's own
    /// limit as the only one.
    /// </summary>
    public int? MaxTicketsPerOrder { get; private set; }

    /// <summary>
    /// Hold duration in minutes for this channel, or null to use the product's.
    /// </summary>
    /// <remarks>
    /// A box office wants a short hold because the buyer is standing there; a partner filling in
    /// a long booking form wants longer. The product's ceiling still applies, so a channel
    /// cannot extend a hold beyond what the product allows.
    /// </remarks>
    public int? HoldMinutesOverride { get; private set; }

    /// <summary>
    /// Named rate-limit tier that overrides the section 5 defaults, or null for the defaults.
    /// </summary>
    public string? RateLimitTier { get; private set; }

    /// <summary>
    /// The partner that sells through this channel, or null for a first-party channel.
    /// </summary>
    public Guid? PartnerId { get; private set; }

    /// <summary>Products this channel may sell when <see cref="CatalogMode"/> is listed-only.</summary>
    public IReadOnlyCollection<ChannelCatalogEntry> Catalog => _catalog;

    /// <summary>
    /// Whether every sale on this channel must come to zero (spec section 8).
    /// </summary>
    public bool IsComplimentary => Type == ChannelType.Internal;

    /// <summary>Creates a channel, suspended until it is explicitly activated.</summary>
    /// <param name="organizationId">Owning tenant. Must not be empty.</param>
    /// <param name="name">Display name. Required, at most 200 characters.</param>
    /// <param name="code">Stable short identifier. Required, at most 32 characters.</param>
    /// <param name="type">What kind of route to market this is.</param>
    /// <param name="paymentMode">Who collects the buyer's money.</param>
    /// <param name="catalogMode">How the sellable catalogue is decided.</param>
    /// <param name="salesWindowOffsetMinutes">Minutes before a slot that selling stops.</param>
    /// <param name="maxTicketsPerOrder">Per-order admission cap, or null for none.</param>
    /// <param name="holdMinutesOverride">Hold duration override, or null to use the product's.</param>
    /// <param name="rateLimitTier">Named rate-limit tier, or null for the defaults.</param>
    /// <returns>The channel, or a validation error.</returns>
    public static Result<Channel> Create(
        Guid organizationId,
        string? name,
        string? code,
        ChannelType type,
        ChannelPaymentMode paymentMode,
        ChannelCatalogMode catalogMode,
        int salesWindowOffsetMinutes = 0,
        int? maxTicketsPerOrder = null,
        int? holdMinutesOverride = null,
        string? rateLimitTier = null)
    {
        if (organizationId == Guid.Empty)
        {
            return Result<Channel>.Failure(ChannelErrors.OrganizationRequired);
        }

        var trimmedName = name?.Trim();
        if (string.IsNullOrEmpty(trimmedName) || trimmedName.Length > 200)
        {
            return Result<Channel>.Failure(ChannelErrors.NameRequired);
        }

        var normalizedCode = code?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(normalizedCode) || normalizedCode.Length > 32)
        {
            return Result<Channel>.Failure(ChannelErrors.CodeRequired);
        }

        if (!Enum.IsDefined(type))
        {
            return Result<Channel>.Failure(ChannelErrors.TypeInvalid);
        }

        if (!Enum.IsDefined(paymentMode))
        {
            return Result<Channel>.Failure(ChannelErrors.PaymentModeInvalid);
        }

        if (!Enum.IsDefined(catalogMode))
        {
            return Result<Channel>.Failure(ChannelErrors.CatalogModeInvalid);
        }

        // Only a partner can be invoiced, because OnAccount means somebody else took the money
        // and owes it to us. A first-party channel on account would describe the organization
        // owing itself, and the partner statement would have nobody to address.
        if (paymentMode == ChannelPaymentMode.OnAccount && type != ChannelType.Partner)
        {
            return Result<Channel>.Failure(ChannelErrors.OnAccountRequiresPartner);
        }

        var settings = ValidateSettings(
            salesWindowOffsetMinutes,
            maxTicketsPerOrder,
            holdMinutesOverride,
            rateLimitTier);

        if (settings.IsFailure)
        {
            return Result<Channel>.Failure(settings.Error);
        }

        return Result<Channel>.Success(new Channel(
            NewId(),
            organizationId,
            trimmedName,
            normalizedCode,
            type,
            paymentMode,
            catalogMode,
            salesWindowOffsetMinutes,
            maxTicketsPerOrder,
            holdMinutesOverride,
            NormalizeTier(rateLimitTier)));
    }

    /// <summary>Edits the channel's name and selling settings.</summary>
    /// <param name="name">New display name.</param>
    /// <param name="paymentMode">Who collects the buyer's money.</param>
    /// <param name="salesWindowOffsetMinutes">Minutes before a slot that selling stops.</param>
    /// <param name="maxTicketsPerOrder">Per-order admission cap, or null for none.</param>
    /// <param name="holdMinutesOverride">Hold duration override, or null to use the product's.</param>
    /// <param name="rateLimitTier">Named rate-limit tier, or null for the defaults.</param>
    /// <returns>Success, or a validation error.</returns>
    /// <remarks>
    /// The type and the code are deliberately not editable. Both appear in issued orders and in
    /// reports already run, so changing either would retitle history rather than describe a new
    /// arrangement; a different arrangement is a different channel.
    /// </remarks>
    public Result Update(
        string? name,
        ChannelPaymentMode paymentMode,
        int salesWindowOffsetMinutes,
        int? maxTicketsPerOrder,
        int? holdMinutesOverride,
        string? rateLimitTier)
    {
        var trimmedName = name?.Trim();
        if (string.IsNullOrEmpty(trimmedName) || trimmedName.Length > 200)
        {
            return Result.Failure(ChannelErrors.NameRequired);
        }

        if (!Enum.IsDefined(paymentMode))
        {
            return Result.Failure(ChannelErrors.PaymentModeInvalid);
        }

        if (paymentMode == ChannelPaymentMode.OnAccount && Type != ChannelType.Partner)
        {
            return Result.Failure(ChannelErrors.OnAccountRequiresPartner);
        }

        var settings = ValidateSettings(
            salesWindowOffsetMinutes,
            maxTicketsPerOrder,
            holdMinutesOverride,
            rateLimitTier);

        if (settings.IsFailure)
        {
            return Result.Failure(settings.Error);
        }

        Name = trimmedName;
        PaymentMode = paymentMode;
        SalesWindowOffsetMinutes = salesWindowOffsetMinutes;
        MaxTicketsPerOrder = maxTicketsPerOrder;
        HoldMinutesOverride = holdMinutesOverride;
        RateLimitTier = NormalizeTier(rateLimitTier);

        return Result.Success();
    }

    /// <summary>Replaces the channel's sellable catalogue.</summary>
    /// <param name="catalogMode">How the catalogue is decided.</param>
    /// <param name="productIds">Products the channel may sell under listed-only mode.</param>
    /// <returns>Success, or a validation error.</returns>
    /// <remarks>
    /// The whole set is replaced rather than merged, as role grants are (ADR 0004): a delta API
    /// makes "remove the last product" indistinguishable from "change nothing", and an operator
    /// withdrawing a product from a reseller needs that to be unambiguous.
    /// </remarks>
    public Result SetCatalog(ChannelCatalogMode catalogMode, IReadOnlyCollection<Guid> productIds)
    {
        ArgumentNullException.ThrowIfNull(productIds);

        if (!Enum.IsDefined(catalogMode))
        {
            return Result.Failure(ChannelErrors.CatalogModeInvalid);
        }

        if (productIds.Any(id => id == Guid.Empty))
        {
            return Result.Failure(ChannelErrors.CatalogProductInvalid);
        }

        // Listing products while in all-products mode would store a set that nothing reads, and
        // an operator who set it would reasonably believe the channel was restricted.
        if (catalogMode == ChannelCatalogMode.AllProducts && productIds.Count > 0)
        {
            return Result.Failure(ChannelErrors.CatalogNotRestricted);
        }

        CatalogMode = catalogMode;
        _catalog.Clear();

        foreach (var productId in productIds.Distinct())
        {
            _catalog.Add(new ChannelCatalogEntry(productId));
        }

        return Result.Success();
    }

    /// <summary>Attaches the channel to a partner.</summary>
    /// <param name="partnerId">The owning partner. Must not be empty.</param>
    /// <returns>Success, or a validation error.</returns>
    public Result AssignToPartner(Guid partnerId)
    {
        if (partnerId == Guid.Empty)
        {
            return Result.Failure(ChannelErrors.PartnerRequired);
        }

        if (Type != ChannelType.Partner)
        {
            return Result.Failure(ChannelErrors.PartnerRequiresPartnerType);
        }

        PartnerId = partnerId;

        return Result.Success();
    }

    /// <summary>Lets the channel open new carts (spec section 12.6, step 6).</summary>
    /// <returns>Success. Idempotent.</returns>
    public Result Activate()
    {
        Status = ChannelStatus.Active;

        return Result.Success();
    }

    /// <summary>
    /// Stops the channel opening new carts. Admissions already sold stay valid.
    /// </summary>
    /// <returns>Success. Idempotent.</returns>
    public Result Suspend()
    {
        Status = ChannelStatus.Suspended;

        return Result.Success();
    }

    /// <summary>Whether this channel may sell the given product.</summary>
    /// <param name="productId">The product being added to a basket.</param>
    /// <returns>True when the product is within the channel's catalogue.</returns>
    public bool MaySell(Guid productId) => CatalogMode switch
    {
        ChannelCatalogMode.AllProducts => true,
        _ => _catalog.Any(entry => entry.ProductId == productId),
    };

    /// <summary>
    /// The last instant this channel may sell a slot that starts at the given time.
    /// </summary>
    /// <param name="slotStartsAt">When the slot starts.</param>
    /// <returns>The channel's own cutoff, which the slot's sales window narrows further.</returns>
    public DateTimeOffset SalesCloseAt(DateTimeOffset slotStartsAt) =>
        slotStartsAt.AddMinutes(-SalesWindowOffsetMinutes);

    /// <summary>Whether this channel may still sell a slot starting at the given time.</summary>
    /// <param name="slotStartsAt">When the slot starts.</param>
    /// <param name="now">The current instant.</param>
    /// <returns>True when the channel's own sales window is still open.</returns>
    public bool IsWithinSalesWindow(DateTimeOffset slotStartsAt, DateTimeOffset now) =>
        now <= SalesCloseAt(slotStartsAt);

    private static Result ValidateSettings(
        int salesWindowOffsetMinutes,
        int? maxTicketsPerOrder,
        int? holdMinutesOverride,
        string? rateLimitTier)
    {
        if (salesWindowOffsetMinutes is < 0 or > MaxSalesWindowOffsetMinutes)
        {
            return Result.Failure(ChannelErrors.SalesWindowOffsetInvalid);
        }

        if (maxTicketsPerOrder is < 1)
        {
            return Result.Failure(ChannelErrors.MaxTicketsPerOrderInvalid);
        }

        // The ceiling is the product's, for the reason recorded on Product.MaxHoldMinutes: a hold
        // is inventory withheld from everyone else, and a channel must not be able to opt out of
        // that limit.
        if (holdMinutesOverride is < 1 or > Ticketing.Domain.Catalog.Product.MaxHoldMinutes)
        {
            return Result.Failure(ChannelErrors.HoldMinutesInvalid);
        }

        if (rateLimitTier?.Trim() is { Length: > 32 })
        {
            return Result.Failure(ChannelErrors.RateLimitTierInvalid);
        }

        return Result.Success();
    }

    private static string? NormalizeTier(string? rateLimitTier)
    {
        var trimmed = rateLimitTier?.Trim();

        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}

/// <summary>Error codes raised by <see cref="Channel"/>.</summary>
public static class ChannelErrors
{
    /// <summary>No owning organization was supplied.</summary>
    public static readonly Error OrganizationRequired = new(
        "CHANNEL_ORGANIZATION_REQUIRED",
        "A channel must belong to an organization.");

    /// <summary>The name was missing, blank, or too long.</summary>
    public static readonly Error NameRequired = new(
        "CHANNEL_NAME_REQUIRED",
        "Channel name is required and must be at most 200 characters.");

    /// <summary>The code was missing, blank, or too long.</summary>
    public static readonly Error CodeRequired = new(
        "CHANNEL_CODE_REQUIRED",
        "Channel code is required and must be at most 32 characters.");

    /// <summary>The type was not one of the defined values.</summary>
    public static readonly Error TypeInvalid = new(
        "CHANNEL_TYPE_INVALID",
        "Channel type must be Web, Mobile, BoxOffice, Kiosk, Partner or Internal.");

    /// <summary>The payment mode was not one of the defined values.</summary>
    public static readonly Error PaymentModeInvalid = new(
        "CHANNEL_PAYMENT_MODE_INVALID",
        "Channel payment mode must be Collected or OnAccount.");

    /// <summary>The catalog mode was not one of the defined values.</summary>
    public static readonly Error CatalogModeInvalid = new(
        "CHANNEL_CATALOG_MODE_INVALID",
        "Channel catalog mode must be AllProducts or ListedOnly.");

    /// <summary>A non-partner channel was set to be invoiced.</summary>
    public static readonly Error OnAccountRequiresPartner = new(
        "CHANNEL_ON_ACCOUNT_REQUIRES_PARTNER",
        "Only a Partner channel can use the OnAccount payment mode.");

    /// <summary>The sales-window offset was negative or beyond the ceiling.</summary>
    public static readonly Error SalesWindowOffsetInvalid = new(
        "CHANNEL_SALES_WINDOW_OFFSET_INVALID",
        "Sales window offset must be between 0 and 40320 minutes.");

    /// <summary>The per-order admission cap was zero or negative.</summary>
    public static readonly Error MaxTicketsPerOrderInvalid = new(
        "CHANNEL_MAX_TICKETS_PER_ORDER_INVALID",
        "Maximum tickets per order must be greater than zero when set.");

    /// <summary>The hold override was outside the product's allowed range.</summary>
    public static readonly Error HoldMinutesInvalid = new(
        "CHANNEL_HOLD_MINUTES_INVALID",
        "Hold duration override must be between 1 and 60 minutes.");

    /// <summary>The rate-limit tier name was too long.</summary>
    public static readonly Error RateLimitTierInvalid = new(
        "CHANNEL_RATE_LIMIT_TIER_INVALID",
        "Rate limit tier must be at most 32 characters.");

    /// <summary>A catalog entry named an empty product id.</summary>
    public static readonly Error CatalogProductInvalid = new(
        "CHANNEL_CATALOG_PRODUCT_INVALID",
        "Every catalog entry must name a product.");

    /// <summary>Products were listed for a channel that sells everything.</summary>
    public static readonly Error CatalogNotRestricted = new(
        "CHANNEL_CATALOG_NOT_RESTRICTED",
        "Products can only be listed when the catalog mode is ListedOnly.");

    /// <summary>No partner was supplied.</summary>
    public static readonly Error PartnerRequired = new(
        "CHANNEL_PARTNER_REQUIRED",
        "A partner assignment must name a partner.");

    /// <summary>A non-partner channel was assigned to a partner.</summary>
    public static readonly Error PartnerRequiresPartnerType = new(
        "CHANNEL_PARTNER_REQUIRES_PARTNER_TYPE",
        "Only a Partner channel can be assigned to a partner.");

    /// <summary>The partner already sells through a different channel.</summary>
    public static readonly Error PartnerHasChannel = new(
        "CHANNEL_PARTNER_HAS_CHANNEL",
        "That partner already sells through another channel.");

    /// <summary>The channel's partner can no longer be changed.</summary>
    public static readonly Error PartnerFixed = new(
        "CHANNEL_PARTNER_FIXED",
        "This channel's partner cannot change once the channel has orders or the partner has credentials.");

    /// <summary>No channel with that id exists in the caller's organization.</summary>
    public static readonly Error NotFound = new(
        "CHANNEL_NOT_FOUND",
        "No channel with that id exists.");

    /// <summary>Another channel in the organization already uses that code.</summary>
    public static readonly Error CodeTaken = new(
        "CHANNEL_CODE_TAKEN",
        "Another channel in this organization already uses that code.");

    /// <summary>The caller's channel is suspended and may not open new carts.</summary>
    public static readonly Error Suspended = new(
        "CHANNEL_SUSPENDED",
        "This channel is suspended and cannot start new carts.");

    /// <summary>The caller's channel may not sell the requested product.</summary>
    public static readonly Error ProductNotInCatalog = new(
        "CHANNEL_PRODUCT_NOT_IN_CATALOG",
        "This channel is not configured to sell that product.");

    /// <summary>The channel's own sales window for this slot has closed.</summary>
    public static readonly Error SalesWindowClosed = new(
        "CHANNEL_SALES_WINDOW_CLOSED",
        "This channel's sales window for that slot has closed.");

    /// <summary>The basket exceeds the channel's per-order admission cap.</summary>
    public static readonly Error OrderLimitExceeded = new(
        "CHANNEL_ORDER_LIMIT_EXCEEDED",
        "This order exceeds the maximum number of tickets allowed on this channel.");

    /// <summary>A catalog entry named a product that does not exist in the organization.</summary>
    public static readonly Error CatalogProductNotFound = new(
        "CHANNEL_CATALOG_PRODUCT_NOT_FOUND",
        "A listed product does not exist in this organization.");
}
