using Ticketing.Domain.Common;

namespace Ticketing.Domain.Catalog;

/// <summary>
/// A category of admission to a product, e.g. Adult, Child or Member. Carries the base price
/// and the per-order quantity limits; the pricing engine layers rules on top of the base price
/// in M3 (docs/design/phase1.md sections 3 and 7).
/// </summary>
public sealed class TicketType : AggregateRoot
{
    /// <summary>Largest per-order quantity any ticket type may allow.</summary>
    /// <remarks>
    /// A ceiling exists so a typo in <c>maxPerOrder</c> cannot let one order consume a whole
    /// slot's inventory. Bulk and group sales are a separate flow, not a very large maximum.
    /// </remarks>
    public const int MaxQuantityCeiling = 100;

    private TicketType(
        Guid id,
        Guid organizationId,
        Guid productId,
        string code,
        string name,
        Money? basePrice,
        int minPerOrder,
        int maxPerOrder) : base(id)
    {
        OrganizationId = organizationId;
        ProductId = productId;
        Code = code;
        Name = name;
        MinPerOrder = minPerOrder;
        MaxPerOrder = maxPerOrder;
        IsActive = true;

        ApplyPrice(basePrice);
    }

    private TicketType()
    {
    }

    /// <summary>Owning tenant. Enforced by an EF Core global query filter.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>The product this ticket type belongs to.</summary>
    public Guid ProductId { get; private set; }

    /// <summary>
    /// Stable machine-readable code, unique within the product, e.g. <c>ADULT</c>. Partners
    /// reference this rather than the display name, which is free to change.
    /// </summary>
    public string Code { get; private set; } = string.Empty;

    /// <summary>Display name shown to buyers.</summary>
    public string Name { get; private set; } = string.Empty;

    /// <summary>
    /// The price amount, or null when no price has been set yet. Mapped as its own column;
    /// read <see cref="BasePrice"/> instead.
    /// </summary>
    public decimal? BasePriceAmount { get; private set; }

    /// <summary>
    /// The ISO 4217 code of <see cref="BasePriceAmount"/>, or null when unpriced. Mapped as its
    /// own column; read <see cref="BasePrice"/> instead.
    /// </summary>
    public string? BasePriceCurrency { get; private set; }

    /// <summary>
    /// The base price, or null when none has been set.
    /// </summary>
    /// <remarks>
    /// Nullable on purpose. Spec section 12.6 refuses to publish a product with an unpriced
    /// ticket type, which only means something if an unpriced one is representable: admins
    /// create the categories first and price them afterwards. Storing zero for "not priced yet"
    /// would make free admission and unfinished configuration indistinguishable.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The stored currency code is not valid ISO 4217, which can only happen if the row was
    /// written outside this aggregate.
    /// </exception>
    public Money? BasePrice => BasePriceAmount is { } amount && BasePriceCurrency is { } code
        ? Money.Of(amount, Currency.FromCode(code).Value)
        : null;

    /// <summary>Smallest quantity a single order may buy of this ticket type.</summary>
    public int MinPerOrder { get; private set; }

    /// <summary>Largest quantity a single order may buy of this ticket type.</summary>
    public int MaxPerOrder { get; private set; }

    /// <summary>
    /// Whether this ticket type may be sold. Deactivating withdraws it from sale without
    /// deleting it, so historical order lines still resolve (invariant 8).
    /// </summary>
    public bool IsActive { get; private set; }

    /// <summary>Creates a ticket type, active and optionally priced.</summary>
    /// <param name="organizationId">Owning tenant. Must not be empty.</param>
    /// <param name="productId">Owning product. Must not be empty.</param>
    /// <param name="code">Stable code, 1 to 32 characters of letters, digits, hyphen or underscore.</param>
    /// <param name="name">Display name. Required, at most 100 characters.</param>
    /// <param name="basePrice">Base price, or null to price it later.</param>
    /// <param name="minPerOrder">Smallest per-order quantity. At least 1.</param>
    /// <param name="maxPerOrder">
    /// Largest per-order quantity. At least <paramref name="minPerOrder"/> and at most
    /// <see cref="MaxQuantityCeiling"/>.
    /// </param>
    /// <returns>The ticket type, or a validation error.</returns>
    public static Result<TicketType> Create(
        Guid organizationId,
        Guid productId,
        string? code,
        string? name,
        Money? basePrice,
        int minPerOrder,
        int maxPerOrder)
    {
        if (organizationId == Guid.Empty)
        {
            return Result<TicketType>.Failure(TicketTypeErrors.OrganizationRequired);
        }

        if (productId == Guid.Empty)
        {
            return Result<TicketType>.Failure(TicketTypeErrors.ProductRequired);
        }

        var normalisedCode = NormaliseCode(code);
        if (normalisedCode is null)
        {
            return Result<TicketType>.Failure(TicketTypeErrors.CodeInvalid);
        }

        var trimmedName = name?.Trim();
        if (string.IsNullOrEmpty(trimmedName) || trimmedName.Length > 100)
        {
            return Result<TicketType>.Failure(TicketTypeErrors.NameRequired);
        }

        if (basePrice is { IsNegative: true })
        {
            return Result<TicketType>.Failure(TicketTypeErrors.PriceNegative);
        }

        var quantities = ValidateQuantities(minPerOrder, maxPerOrder);
        if (quantities.IsFailure)
        {
            return Result<TicketType>.Failure(quantities.Error);
        }

        return Result<TicketType>.Success(new TicketType(
            RoutedId.CreateBeside(productId),
            organizationId,
            productId,
            normalisedCode,
            trimmedName,
            basePrice,
            minPerOrder,
            maxPerOrder));
    }

    /// <summary>Edits the display name, price and quantity limits.</summary>
    /// <param name="name">New display name.</param>
    /// <param name="basePrice">New base price, or null to clear it.</param>
    /// <param name="minPerOrder">New smallest per-order quantity.</param>
    /// <param name="maxPerOrder">New largest per-order quantity.</param>
    /// <returns>Success, or a validation error.</returns>
    /// <remarks>
    /// The code is not editable: partners and stored order lines reference it, so changing it
    /// would repoint their data. Create a new ticket type and deactivate this one instead.
    /// Changing the price never alters what an existing order was charged, because prices are
    /// frozen on the order line at checkout (invariant 4).
    /// </remarks>
    public Result Update(string? name, Money? basePrice, int minPerOrder, int maxPerOrder)
    {
        var trimmedName = name?.Trim();
        if (string.IsNullOrEmpty(trimmedName) || trimmedName.Length > 100)
        {
            return Result.Failure(TicketTypeErrors.NameRequired);
        }

        if (basePrice is { IsNegative: true })
        {
            return Result.Failure(TicketTypeErrors.PriceNegative);
        }

        var quantities = ValidateQuantities(minPerOrder, maxPerOrder);
        if (quantities.IsFailure)
        {
            return quantities;
        }

        Name = trimmedName;
        MinPerOrder = minPerOrder;
        MaxPerOrder = maxPerOrder;
        ApplyPrice(basePrice);

        return Result.Success();
    }

    /// <summary>Withdraws this ticket type from sale. Existing tickets stay valid.</summary>
    /// <returns>Success. Idempotent.</returns>
    public Result Deactivate()
    {
        IsActive = false;

        return Result.Success();
    }

    /// <summary>Returns this ticket type to sale.</summary>
    /// <returns>Success. Idempotent.</returns>
    public Result Activate()
    {
        IsActive = true;

        return Result.Success();
    }

    private static Result ValidateQuantities(int minPerOrder, int maxPerOrder)
    {
        if (minPerOrder < 1 || maxPerOrder < minPerOrder || maxPerOrder > MaxQuantityCeiling)
        {
            return Result.Failure(TicketTypeErrors.QuantityRangeInvalid);
        }

        return Result.Success();
    }

    private static string? NormaliseCode(string? code)
    {
        var trimmed = code?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 32)
        {
            return null;
        }

        // Uppercased so ADULT and adult cannot both exist on one product and look distinct
        // to an operator while being the same category to a buyer.
        return trimmed.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            ? trimmed.ToUpperInvariant()
            : null;
    }

    private void ApplyPrice(Money? basePrice)
    {
        BasePriceAmount = basePrice?.Amount;
        BasePriceCurrency = basePrice?.Currency.Code;
    }
}

/// <summary>Error codes raised by <see cref="TicketType"/>.</summary>
public static class TicketTypeErrors
{
    /// <summary>No owning organization was supplied.</summary>
    public static readonly Error OrganizationRequired = new(
        "TICKET_TYPE_ORGANIZATION_REQUIRED",
        "A ticket type must belong to an organization.");

    /// <summary>No owning product was supplied.</summary>
    public static readonly Error ProductRequired = new(
        "TICKET_TYPE_PRODUCT_REQUIRED",
        "A ticket type must belong to a product.");

    /// <summary>The code was missing, too long, or contained unsupported characters.</summary>
    public static readonly Error CodeInvalid = new(
        "TICKET_TYPE_CODE_INVALID",
        "Ticket type code is required and must be at most 32 characters of letters, digits, hyphen or underscore.");

    /// <summary>Another ticket type on this product already uses the code.</summary>
    public static readonly Error CodeTaken = new(
        "TICKET_TYPE_CODE_TAKEN",
        "Another ticket type on this product already uses that code.");

    /// <summary>The name was missing, blank, or too long.</summary>
    public static readonly Error NameRequired = new(
        "TICKET_TYPE_NAME_REQUIRED",
        "Ticket type name is required and must be at most 100 characters.");

    /// <summary>The base price was below zero.</summary>
    public static readonly Error PriceNegative = new(
        "TICKET_TYPE_PRICE_NEGATIVE",
        "Ticket type base price must not be negative.");

    /// <summary>The per-order quantity range was not usable.</summary>
    public static readonly Error QuantityRangeInvalid = new(
        "TICKET_TYPE_QUANTITY_RANGE_INVALID",
        "Ticket type quantities must satisfy 1 <= minPerOrder <= maxPerOrder <= 100.");

    /// <summary>No ticket type with that id exists on this product.</summary>
    public static readonly Error NotFound = new(
        "TICKET_TYPE_NOT_FOUND",
        "No ticket type with that id exists on this product.");
}
