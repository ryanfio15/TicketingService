using Ticketing.Application.Abstractions;
using Ticketing.Application.Catalog.Products;
using Ticketing.Application.Common;
using Ticketing.Contracts;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Common;

namespace Ticketing.Application.Catalog.TicketTypes;

/// <summary>
/// Ticket type administration within a product (spec section 12).
/// </summary>
/// <param name="ticketTypes">Ticket type persistence.</param>
/// <param name="products">Product persistence, for the owning product's state.</param>
/// <param name="unitOfWork">Commit point.</param>
/// <param name="auditLog">Audit trail.</param>
/// <param name="tenantContext">The organization the caller acts for.</param>
public sealed class TicketTypeService(
    ITicketTypeRepository ticketTypes,
    IProductRepository products,
    IUnitOfWork unitOfWork,
    IAuditLog auditLog,
    ITenantContext tenantContext)
{
    /// <summary>Adds a ticket type to a product.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="request">The ticket type to add.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The created ticket type, or a validation, conflict or not-found error.</returns>
    public async Task<Result<TicketTypeResponse>> CreateAsync(
        Guid productId,
        CreateTicketTypeRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var product = await RequireWritableProductAsync(productId, cancellationToken)
            .ConfigureAwait(false);

        if (product.IsFailure)
        {
            return Result<TicketTypeResponse>.Failure(product.Error);
        }

        var price = ReadPrice(request.BasePrice);
        if (price.IsFailure)
        {
            return Result<TicketTypeResponse>.Failure(price.Error);
        }

        var ticketType = TicketType.Create(
            tenantContext.OrganizationId,
            productId,
            request.Code,
            request.Name,
            price.Value,
            request.MinPerOrder,
            request.MaxPerOrder);

        if (ticketType.IsFailure)
        {
            return Result<TicketTypeResponse>.Failure(ticketType.Error);
        }

        // Pre-checked for a clear 409 rather than letting the unique index surface as a 500.
        // The index is still the real guarantee: two concurrent creates can both pass here.
        if (await ticketTypes
                .CodeExistsAsync(productId, ticketType.Value.Code, cancellationToken)
                .ConfigureAwait(false))
        {
            return Result<TicketTypeResponse>.Failure(TicketTypeErrors.CodeTaken);
        }

        ticketTypes.Add(ticketType.Value);

        auditLog.Record(
            nameof(TicketType),
            ticketType.Value.Id.ToString(),
            "Created",
            after: Snapshot(ticketType.Value));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<TicketTypeResponse>.Success(ToResponse(ticketType.Value));
    }

    /// <summary>Reads one ticket type.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="id">The ticket type id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The ticket type, or <see cref="TicketTypeErrors.NotFound"/>.</returns>
    public async Task<Result<TicketTypeResponse>> GetAsync(
        Guid productId,
        Guid id,
        CancellationToken cancellationToken)
    {
        var ticketType = await ticketTypes
            .GetAsync(productId, id, cancellationToken)
            .ConfigureAwait(false);

        return ticketType is null
            ? Result<TicketTypeResponse>.Failure(TicketTypeErrors.NotFound)
            : Result<TicketTypeResponse>.Success(ToResponse(ticketType));
    }

    /// <summary>Reads a page of a product's ticket types.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="cursor">Opaque cursor from a previous page, or null to start.</param>
    /// <param name="limit">Requested page size; clamped to the allowed range.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A page of ticket types, or a cursor or not-found error.</returns>
    public async Task<Result<Page<TicketTypeResponse>>> ListAsync(
        Guid productId,
        string? cursor,
        int? limit,
        CancellationToken cancellationToken)
    {
        // Distinguishes "no such product" from "a product with no ticket types", which an empty
        // page alone would hide.
        if (!await ProductExistsAsync(productId, cancellationToken).ConfigureAwait(false))
        {
            return Result<Page<TicketTypeResponse>>.Failure(ProductErrors.NotFound);
        }

        var afterId = Cursor.Decode(cursor);
        if (afterId.IsFailure)
        {
            return Result<Page<TicketTypeResponse>>.Failure(afterId.Error);
        }

        var pageSize = PageLimits.Clamp(limit);

        var rows = await ticketTypes
            .ListAsync(productId, afterId.Value, pageSize + 1, cancellationToken)
            .ConfigureAwait(false);

        var hasMore = rows.Count > pageSize;
        var items = (hasMore ? rows.Take(pageSize) : rows).Select(ToResponse).ToList();

        var nextCursor = hasMore && items.Count > 0 ? Cursor.Encode(items[^1].Id) : null;

        return Result<Page<TicketTypeResponse>>.Success(
            new Page<TicketTypeResponse>(items, nextCursor));
    }

    /// <summary>Updates a ticket type.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="id">The ticket type id.</param>
    /// <param name="request">The requested changes.</param>
    /// <param name="expectedRowVersion">Row version from the caller's <c>If-Match</c> header.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated ticket type, or a validation, concurrency or not-found error.</returns>
    public async Task<Result<TicketTypeResponse>> UpdateAsync(
        Guid productId,
        Guid id,
        UpdateTicketTypeRequest request,
        byte[] expectedRowVersion,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(expectedRowVersion);

        var product = await RequireWritableProductAsync(productId, cancellationToken)
            .ConfigureAwait(false);

        if (product.IsFailure)
        {
            return Result<TicketTypeResponse>.Failure(product.Error);
        }

        var ticketType = await ticketTypes
            .GetAsync(productId, id, cancellationToken)
            .ConfigureAwait(false);

        if (ticketType is null)
        {
            return Result<TicketTypeResponse>.Failure(TicketTypeErrors.NotFound);
        }

        if (!ticketType.RowVersion.AsSpan().SequenceEqual(expectedRowVersion))
        {
            return Result<TicketTypeResponse>.Failure(ConcurrencyErrors.ETagStale);
        }

        var price = ReadPrice(request.BasePrice);
        if (price.IsFailure)
        {
            return Result<TicketTypeResponse>.Failure(price.Error);
        }

        var before = Snapshot(ticketType);

        var update = ticketType.Update(
            request.Name,
            price.Value,
            request.MinPerOrder,
            request.MaxPerOrder);

        if (update.IsFailure)
        {
            return Result<TicketTypeResponse>.Failure(update.Error);
        }

        // Price changes are a sensitive action: they decide what buyers are charged next.
        auditLog.Record(nameof(TicketType), ticketType.Id.ToString(), "Updated", before, Snapshot(ticketType));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<TicketTypeResponse>.Success(ToResponse(ticketType));
    }

    /// <summary>Withdraws a ticket type from sale.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="id">The ticket type id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The deactivated ticket type, or not found. Idempotent.</returns>
    public Task<Result<TicketTypeResponse>> DeactivateAsync(
        Guid productId,
        Guid id,
        CancellationToken cancellationToken) =>
        SetActiveAsync(productId, id, active: false, cancellationToken);

    /// <summary>Returns a ticket type to sale.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="id">The ticket type id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The activated ticket type, or not found. Idempotent.</returns>
    public Task<Result<TicketTypeResponse>> ActivateAsync(
        Guid productId,
        Guid id,
        CancellationToken cancellationToken) =>
        SetActiveAsync(productId, id, active: true, cancellationToken);

    private async Task<Result<TicketTypeResponse>> SetActiveAsync(
        Guid productId,
        Guid id,
        bool active,
        CancellationToken cancellationToken)
    {
        var product = await RequireWritableProductAsync(productId, cancellationToken)
            .ConfigureAwait(false);

        if (product.IsFailure)
        {
            return Result<TicketTypeResponse>.Failure(product.Error);
        }

        var ticketType = await ticketTypes
            .GetAsync(productId, id, cancellationToken)
            .ConfigureAwait(false);

        if (ticketType is null)
        {
            return Result<TicketTypeResponse>.Failure(TicketTypeErrors.NotFound);
        }

        if (ticketType.IsActive == active)
        {
            return Result<TicketTypeResponse>.Success(ToResponse(ticketType));
        }

        var before = Snapshot(ticketType);

        if (active)
        {
            ticketType.Activate();
        }
        else
        {
            ticketType.Deactivate();
        }

        auditLog.Record(
            nameof(TicketType),
            ticketType.Id.ToString(),
            active ? "Activated" : "Deactivated",
            before,
            Snapshot(ticketType));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<TicketTypeResponse>.Success(ToResponse(ticketType));
    }

    /// <summary>
    /// Loads the owning product and refuses when it is absent or archived.
    /// </summary>
    /// <remarks>
    /// An archived product's configuration is frozen so that what past buyers were sold stays
    /// intact (invariant 8). Deactivating a ticket type is blocked too: the product is already
    /// withdrawn, so there is nothing to withdraw it from.
    /// </remarks>
    private async Task<Result> RequireWritableProductAsync(
        Guid productId,
        CancellationToken cancellationToken)
    {
        var product = await products.GetAsync(productId, cancellationToken).ConfigureAwait(false);

        if (product is null)
        {
            return Result.Failure(ProductErrors.NotFound);
        }

        return product.Status == ProductStatus.Archived
            ? Result.Failure(ProductErrors.ArchivedIsReadOnly)
            : Result.Success();
    }

    private async Task<bool> ProductExistsAsync(Guid productId, CancellationToken cancellationToken) =>
        await products.GetAsync(productId, cancellationToken).ConfigureAwait(false) is not null;

    private static Result<Money?> ReadPrice(MoneyDto? price)
    {
        if (price is null)
        {
            return Result<Money?>.Success(null);
        }

        var money = price.ToMoney();

        return money.IsFailure
            ? Result<Money?>.Failure(money.Error)
            : Result<Money?>.Success(money.Value);
    }

    private static TicketTypeResponse ToResponse(TicketType ticketType) => new(
        ticketType.Id,
        ticketType.ProductId,
        ticketType.Code,
        ticketType.Name,
        MoneyDto.From(ticketType.BasePrice),
        ticketType.MinPerOrder,
        ticketType.MaxPerOrder,
        ticketType.IsActive,
        ETag.Format(ticketType.RowVersion));

    private static string Snapshot(TicketType ticketType) =>
        $$"""
        {"code":{{Json(ticketType.Code)}},"name":{{Json(ticketType.Name)}},"basePrice":{{Price(ticketType)}},"minPerOrder":{{ticketType.MinPerOrder}},"maxPerOrder":{{ticketType.MaxPerOrder}},"isActive":{{(ticketType.IsActive ? "true" : "false")}}}
        """;

    private static string Price(TicketType ticketType) =>
        ticketType.BasePrice is { } price
            ? Json($"{price.Currency.Format(price.Amount)} {price.Currency.Code}")
            : "null";

    private static string Json(string value) => System.Text.Json.JsonSerializer.Serialize(value);
}
