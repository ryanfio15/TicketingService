using Ticketing.Domain.Common;

namespace Ticketing.Domain.Catalog;

/// <summary>What kind of thing a product is. Configuration only; the pipeline is identical.</summary>
public enum ProductKind
{
    /// <summary>A dated event with a start time, e.g. a concert or a showing.</summary>
    Event = 1,

    /// <summary>Timed entry to a venue over a window, e.g. a museum admission.</summary>
    TimedAdmission = 2,

    /// <summary>A scheduled class or tour with an instructor and a roster.</summary>
    Class = 3,

    /// <summary>A booked resource for a period, e.g. a tee time or a lane.</summary>
    Reservation = 4,
}

/// <summary>Lifecycle of a <see cref="Product"/>.</summary>
public enum ProductStatus
{
    /// <summary>Being configured. Never sellable, however complete it looks.</summary>
    Draft = 1,

    /// <summary>Sellable, subject to each slot's own sales window.</summary>
    Published = 2,

    /// <summary>Withdrawn. Existing tickets stay valid; no new sales.</summary>
    Archived = 3,
}

/// <summary>
/// Anything sellable: an event, a timed admission, a class, a reservation type. A product runs
/// as dated slots, and each slot has its own inventory (spec section 3).
/// </summary>
public sealed class Product : AggregateRoot
{
    /// <summary>Hold duration a product gets when none is specified, in minutes.</summary>
    /// <remarks>Spec section 6: "Default hold time is 10 minutes, configurable per product."</remarks>
    public const int DefaultHoldMinutes = 10;

    /// <summary>Longest hold a product may configure, in minutes.</summary>
    /// <remarks>
    /// A ceiling exists because a hold is inventory withheld from everyone else. An hour-long
    /// hold on a popular slot is indistinguishable from a denial-of-service, and the buyer who
    /// abandoned their basket forty minutes ago is not coming back.
    /// </remarks>
    public const int MaxHoldMinutes = 60;

    /// <summary>The most orders per second that can be expected of a product.</summary>
    public const int MaxExpectedOrdersPerSecond = 100_000;

    private Product(
        Guid id,
        Guid organizationId,
        Guid venueId,
        string name,
        ProductKind kind,
        string? description,
        int defaultSlotCapacity,
        int holdMinutes) : base(id)
    {
        OrganizationId = organizationId;
        VenueId = venueId;
        Name = name;
        Kind = kind;
        Description = description;
        DefaultSlotCapacity = defaultSlotCapacity;
        HoldMinutes = holdMinutes;
        Status = ProductStatus.Draft;
    }

    private Product()
    {
    }

    /// <summary>Owning tenant. Enforced by an EF Core global query filter.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>Where this product's slots happen.</summary>
    public Guid VenueId { get; private set; }

    /// <summary>Display name.</summary>
    public string Name { get; private set; } = string.Empty;

    /// <summary>What kind of product this is.</summary>
    public ProductKind Kind { get; private set; }

    /// <summary>Optional long description shown to buyers.</summary>
    public string? Description { get; private set; }

    /// <summary>
    /// Capacity each new slot gets unless overridden. The venue's own limit still applies.
    /// </summary>
    public int DefaultSlotCapacity { get; private set; }

    /// <summary>
    /// How long a hold on this product's inventory lasts before it lapses, in minutes.
    /// </summary>
    /// <remarks>
    /// Spec section 6 makes this per-product because the right answer depends on what is being
    /// sold: a timed museum admission can afford ten minutes, while a high-demand on-sale wants
    /// the units back faster, and a reservation with a long form to fill in wants longer.
    /// </remarks>
    public int HoldMinutes { get; private set; }

    /// <summary>Current lifecycle state.</summary>
    public ProductStatus Status { get; private set; }

    /// <summary>
    /// Hours before a slot starts after which its tickets can no longer be refunded, or null
    /// when the product is refundable right up to the end of its entry window.
    /// </summary>
    /// <remarks>
    /// Spec section 11: "refundable until a cutoff (for example 24 hours before the slot)".
    /// Null rather than zero for "no cutoff", because zero is a meaningful policy — refundable
    /// until the moment it starts — and the two must not collapse into each other.
    /// </remarks>
    public int? RefundCutoffHours { get; private set; }

    /// <summary>
    /// What the organization keeps from each refunded ticket, in the product's currency. Zero
    /// when the product charges nothing to refund.
    /// </summary>
    public decimal RefundFee { get; private set; }

    /// <summary>What the organization charges to move an admission to another slot.</summary>
    public decimal ExchangeFee { get; private set; }

    /// <summary>
    /// How many orders per second the organization expects when sales open, or null to have it estimated from
    /// the stock. Databases are added ahead of time for it. It limits nothing.
    /// </summary>
    public int? ExpectedOrdersPerSecond { get; private set; }

    /// <summary>Sets how many orders per second are expected when sales open.</summary>
    /// <param name="ordersPerSecond">From 1 to <see cref="MaxExpectedOrdersPerSecond"/>, or null for an estimate.</param>
    /// <returns>Success, or a validation error.</returns>
    public Result Expect(int? ordersPerSecond)
    {
        if (Status == ProductStatus.Archived)
        {
            return Result.Failure(ProductErrors.ArchivedIsReadOnly);
        }

        if (ordersPerSecond is < 1 or > MaxExpectedOrdersPerSecond)
        {
            return Result.Failure(ProductErrors.ExpectedOrdersInvalid);
        }

        ExpectedOrdersPerSecond = ordersPerSecond;

        return Result.Success();
    }

    /// <summary>Sets the exchange fee (spec section 11).</summary>
    /// <param name="fee">What to charge per exchange. Must not be negative.</param>
    /// <returns>Success, or a validation error.</returns>
    public Result SetExchangeFee(decimal fee)
    {
        if (fee < 0m)
        {
            return Result.Failure(ProductErrors.RefundPolicyInvalid);
        }

        ExchangeFee = fee;

        return Result.Success();
    }

    /// <summary>Sets the refund policy (spec section 11).</summary>
    /// <param name="cutoffHours">Hours before start after which refunds stop, or null for none.</param>
    /// <param name="fee">What to keep per refunded ticket. Must not be negative.</param>
    /// <returns>Success, or a validation error.</returns>
    public Result SetRefundPolicy(int? cutoffHours, decimal fee)
    {
        if (cutoffHours is < 0)
        {
            return Result.Failure(ProductErrors.RefundPolicyInvalid);
        }

        if (fee < 0m)
        {
            return Result.Failure(ProductErrors.RefundPolicyInvalid);
        }

        RefundCutoffHours = cutoffHours;
        RefundFee = fee;

        return Result.Success();
    }

    /// <summary>Whether a slot starting at the given time may still be refunded.</summary>
    /// <param name="slotStartsAt">When the slot starts.</param>
    /// <param name="now">The current instant.</param>
    /// <returns>True when the policy still allows a refund.</returns>
    /// <remarks>
    /// A domain rule rather than a query, because "may this be refunded" is asked by the refund
    /// service before it does anything and by a client deciding whether to offer the button.
    /// </remarks>
    public bool IsRefundableAt(DateTimeOffset slotStartsAt, DateTimeOffset now) =>
        RefundCutoffHours is not { } cutoff || now <= slotStartsAt.AddHours(-cutoff);

    /// <summary>Creates a product in <see cref="ProductStatus.Draft"/>.</summary>
    /// <param name="organizationId">Owning tenant. Must not be empty.</param>
    /// <param name="venueId">Owning venue. Must not be empty.</param>
    /// <param name="name">Display name. Required, at most 200 characters.</param>
    /// <param name="kind">What kind of product this is.</param>
    /// <param name="description">Optional description, at most 2000 characters.</param>
    /// <param name="defaultSlotCapacity">Default capacity per slot. Must be greater than zero.</param>
    /// <param name="holdMinutes">
    /// How long a hold lasts, from 1 to <see cref="MaxHoldMinutes"/>. Defaults to
    /// <see cref="DefaultHoldMinutes"/>.
    /// </param>
    /// <param name="slice">
    /// The slice of the data the product and everything sold for it live in (<see cref="RoutedId"/>).
    /// </param>
    /// <returns>The product, or a validation error.</returns>
    public static Result<Product> Create(
        Guid organizationId,
        Guid venueId,
        string? name,
        ProductKind kind,
        string? description,
        int defaultSlotCapacity,
        int holdMinutes = DefaultHoldMinutes,
        int slice = RoutedId.First)
    {
        if (organizationId == Guid.Empty)
        {
            return Result<Product>.Failure(ProductErrors.OrganizationRequired);
        }

        if (venueId == Guid.Empty)
        {
            return Result<Product>.Failure(ProductErrors.VenueRequired);
        }

        var trimmedName = name?.Trim();
        if (string.IsNullOrEmpty(trimmedName) || trimmedName.Length > 200)
        {
            return Result<Product>.Failure(ProductErrors.NameRequired);
        }

        if (!Enum.IsDefined(kind))
        {
            return Result<Product>.Failure(ProductErrors.KindInvalid);
        }

        var trimmedDescription = description?.Trim();
        if (trimmedDescription is { Length: > 2000 })
        {
            return Result<Product>.Failure(ProductErrors.DescriptionTooLong);
        }

        if (defaultSlotCapacity <= 0)
        {
            return Result<Product>.Failure(ProductErrors.CapacityInvalid);
        }

        if (holdMinutes is < 1 or > MaxHoldMinutes)
        {
            return Result<Product>.Failure(ProductErrors.HoldMinutesInvalid);
        }

        return Result<Product>.Success(new Product(
            RoutedId.Create(slice),
            organizationId,
            venueId,
            trimmedName,
            kind,
            string.IsNullOrEmpty(trimmedDescription) ? null : trimmedDescription,
            defaultSlotCapacity,
            holdMinutes));
    }

    /// <summary>Edits the product's descriptive fields and default capacity.</summary>
    /// <param name="name">New display name.</param>
    /// <param name="description">New description, or null to clear it.</param>
    /// <param name="defaultSlotCapacity">New default capacity per slot.</param>
    /// <returns>Success, or a validation error.</returns>
    /// <remarks>
    /// Editing an archived product is rejected: it exists only so historical orders and tickets
    /// still resolve, and changing its name would silently rewrite what past buyers were sold.
    /// Changing the default capacity never alters slots that already exist.
    /// </remarks>
    public Result Update(
        string? name,
        string? description,
        int defaultSlotCapacity,
        int holdMinutes = DefaultHoldMinutes)
    {
        if (Status == ProductStatus.Archived)
        {
            return Result.Failure(ProductErrors.ArchivedIsReadOnly);
        }

        var trimmedName = name?.Trim();
        if (string.IsNullOrEmpty(trimmedName) || trimmedName.Length > 200)
        {
            return Result.Failure(ProductErrors.NameRequired);
        }

        var trimmedDescription = description?.Trim();
        if (trimmedDescription is { Length: > 2000 })
        {
            return Result.Failure(ProductErrors.DescriptionTooLong);
        }

        if (defaultSlotCapacity <= 0)
        {
            return Result.Failure(ProductErrors.CapacityInvalid);
        }

        if (holdMinutes is < 1 or > MaxHoldMinutes)
        {
            return Result.Failure(ProductErrors.HoldMinutesInvalid);
        }

        Name = trimmedName;
        Description = string.IsNullOrEmpty(trimmedDescription) ? null : trimmedDescription;
        DefaultSlotCapacity = defaultSlotCapacity;

        // Only affects holds placed from now on. Shortening it must not retroactively expire a
        // hold a buyer is part-way through paying for.
        HoldMinutes = holdMinutes;

        return Result.Success();
    }

    /// <summary>
    /// Publishes the product, making it sellable.
    /// </summary>
    /// <param name="readiness">What the catalog knows about this product's completeness.</param>
    /// <returns>Success, or the first unmet publish rule.</returns>
    /// <remarks>
    /// The rules come from spec section 12.6: at least one ticket type, a price, one future
    /// slot, and capacity above zero. They are checked here rather than in the service so that
    /// no caller can publish an unsellable product by taking a different code path. The facts
    /// are passed in because they live in other aggregates; the decision stays in this one.
    /// </remarks>
    public Result Publish(ProductReadiness readiness)
    {
        ArgumentNullException.ThrowIfNull(readiness);

        if (Status == ProductStatus.Archived)
        {
            return Result.Failure(ProductErrors.ArchivedIsReadOnly);
        }

        if (Status == ProductStatus.Published)
        {
            // Idempotent: re-publishing a published product is not an error, so a retried
            // request after a dropped response does not fail.
            return Result.Success();
        }

        if (readiness.TicketTypeCount == 0)
        {
            return Result.Failure(ProductErrors.NoTicketTypes);
        }

        if (!readiness.EveryTicketTypeHasAPrice)
        {
            return Result.Failure(ProductErrors.TicketTypeWithoutPrice);
        }

        if (readiness.FutureSlotCount == 0)
        {
            return Result.Failure(ProductErrors.NoFutureSlots);
        }

        if (DefaultSlotCapacity <= 0)
        {
            return Result.Failure(ProductErrors.CapacityInvalid);
        }

        Status = ProductStatus.Published;

        return Result.Success();
    }

    /// <summary>Archives the product. Existing tickets stay valid.</summary>
    /// <returns>Success. Idempotent.</returns>
    public Result Archive()
    {
        Status = ProductStatus.Archived;

        return Result.Success();
    }
}

/// <summary>
/// Facts from other aggregates that the publish decision depends on.
/// </summary>
/// <param name="TicketTypeCount">How many ticket types the product has.</param>
/// <param name="EveryTicketTypeHasAPrice">
/// Whether every ticket type has a base price. A ticket type with no price would be sold for
/// nothing, so a partial configuration must block publishing rather than default to zero.
/// </param>
/// <param name="FutureSlotCount">
/// How many of the product's slots start after now. A product whose every slot is in the past
/// is not sellable, however complete the rest of its configuration is.
/// </param>
public sealed record ProductReadiness(
    int TicketTypeCount,
    bool EveryTicketTypeHasAPrice,
    int FutureSlotCount);

/// <summary>Error codes raised by <see cref="Product"/>.</summary>
public static class ProductErrors
{
    /// <summary>A refund cutoff or fee was negative.</summary>
    public static readonly Error RefundPolicyInvalid = new(
        "PRODUCT_REFUND_POLICY_INVALID",
        "A refund cutoff and fee must not be negative.");

    /// <summary>No owning organization was supplied.</summary>
    public static readonly Error OrganizationRequired = new(
        "PRODUCT_ORGANIZATION_REQUIRED",
        "A product must belong to an organization.");

    /// <summary>No venue was supplied.</summary>
    public static readonly Error VenueRequired = new(
        "PRODUCT_VENUE_REQUIRED",
        "A product must belong to a venue.");

    /// <summary>The name was missing, blank, or too long.</summary>
    public static readonly Error NameRequired = new(
        "PRODUCT_NAME_REQUIRED",
        "Product name is required and must be at most 200 characters.");

    /// <summary>The kind was not one of the defined values.</summary>
    public static readonly Error KindInvalid = new(
        "PRODUCT_KIND_INVALID",
        "Product kind must be Event, TimedAdmission, Class or Reservation.");

    /// <summary>The description exceeded the stored length.</summary>
    public static readonly Error DescriptionTooLong = new(
        "PRODUCT_DESCRIPTION_TOO_LONG",
        "Product description must be at most 2000 characters.");

    /// <summary>Default slot capacity was zero or negative.</summary>
    public static readonly Error CapacityInvalid = new(
        "PRODUCT_CAPACITY_INVALID",
        "Product default slot capacity must be greater than zero.");

    /// <summary>The configured hold duration was outside the allowed range.</summary>
    public static readonly Error HoldMinutesInvalid = new(
        "PRODUCT_HOLD_MINUTES_INVALID",
        "Hold duration must be between 1 and 60 minutes.");

    /// <summary>The expected number of orders per second was outside the allowed range.</summary>
    public static readonly Error ExpectedOrdersInvalid = new(
        "PRODUCT_EXPECTED_ORDERS_INVALID",
        "Expected orders per second must be between 1 and 100000.");

    /// <summary>No product with that id exists in the caller's organization.</summary>
    public static readonly Error NotFound = new(
        "PRODUCT_NOT_FOUND",
        "No product with that id exists.");

    /// <summary>The referenced venue does not exist in the caller's organization.</summary>
    public static readonly Error VenueNotFound = new(
        "PRODUCT_VENUE_NOT_FOUND",
        "No venue with that id exists in this organization.");

    /// <summary>An archived product cannot be edited or published.</summary>
    public static readonly Error ArchivedIsReadOnly = new(
        "PRODUCT_ARCHIVED",
        "An archived product cannot be changed. Existing tickets remain valid.");

    /// <summary>Publishing was refused: the product has no ticket types.</summary>
    public static readonly Error NoTicketTypes = new(
        "PRODUCT_NOT_SELLABLE_NO_TICKET_TYPES",
        "A product needs at least one ticket type before it can be published.");

    /// <summary>Publishing was refused: a ticket type has no price.</summary>
    public static readonly Error TicketTypeWithoutPrice = new(
        "PRODUCT_NOT_SELLABLE_TICKET_TYPE_WITHOUT_PRICE",
        "Every ticket type needs a base price before the product can be published.");

    /// <summary>Publishing was refused: no slot starts in the future.</summary>
    public static readonly Error NoFutureSlots = new(
        "PRODUCT_NOT_SELLABLE_NO_FUTURE_SLOTS",
        "A product needs at least one slot in the future before it can be published.");
}
