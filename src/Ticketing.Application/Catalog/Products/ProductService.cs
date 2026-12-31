using Ticketing.Application.Abstractions;
using Ticketing.Application.Common;
using Ticketing.Application.Sharding;
using Ticketing.Contracts;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Common;

namespace Ticketing.Application.Catalog.Products;

/// <summary>
/// Product administration and publishing (spec section 12).
/// </summary>
/// <param name="products">Product persistence.</param>
/// <param name="readiness">Cross-aggregate publish facts.</param>
/// <param name="router">Finds the database holding what is asked for.</param>
/// <param name="unitOfWork">Commit point.</param>
/// <param name="auditLog">Audit trail.</param>
/// <param name="tenantContext">The organization the caller acts for.</param>
/// <param name="timeProvider">Clock used to decide which slots count as future.</param>
public sealed class ProductService(
    IProductRepository products,
    IProductReadinessReader readiness,
    IShardRouter router,
    IUnitOfWork unitOfWork,
    IAuditLog auditLog,
    ITenantContext tenantContext,
    TimeProvider timeProvider)
{
    /// <summary>Creates a product in Draft.</summary>
    /// <param name="request">The product to create.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The created product, or a validation error.</returns>
    public async Task<Result<ProductResponse>> CreateAsync(
        CreateProductRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Checked before constructing so a product can never reference a venue the caller
        // cannot see. The query filter makes another tenant's venue indistinguishable from a
        // nonexistent one, which is the intent.
        if (!await products.VenueExistsAsync(request.VenueId, cancellationToken).ConfigureAwait(false))
        {
            return Result<ProductResponse>.Failure(ProductErrors.VenueNotFound);
        }

        // Venues are read from the control database; from here on the work is on the shard chosen for
        // the new product, which its slots, stock, orders and tickets will share.
        var slice = await router.PlaceNewSliceAsync(cancellationToken).ConfigureAwait(false);

        var product = Product.Create(
            tenantContext.OrganizationId,
            request.VenueId,
            request.Name,
            request.Kind,
            request.Description,
            request.DefaultSlotCapacity,
            request.HoldMinutes ?? Product.DefaultHoldMinutes,
            slice);

        if (product.IsFailure)
        {
            return Result<ProductResponse>.Failure(product.Error);
        }

        products.Add(product.Value);

        auditLog.Record(
            nameof(Product),
            product.Value.Id.ToString(),
            "Created",
            after: Snapshot(product.Value));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<ProductResponse>.Success(ToResponse(product.Value));
    }

    /// <summary>Reads one product.</summary>
    /// <param name="id">The product id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The product, or <see cref="ProductErrors.NotFound"/>.</returns>
    public async Task<Result<ProductResponse>> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var product = await products.GetAsync(id, cancellationToken).ConfigureAwait(false);

        return product is null
            ? Result<ProductResponse>.Failure(ProductErrors.NotFound)
            : Result<ProductResponse>.Success(ToResponse(product));
    }

    /// <summary>Reads a page of products.</summary>
    /// <param name="venueId">Restrict to one venue, or null for all.</param>
    /// <param name="status">Restrict to one lifecycle state, or null for all.</param>
    /// <param name="cursor">Opaque cursor from a previous page, or null to start.</param>
    /// <param name="limit">Requested page size; clamped to the allowed range.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A page of products, or a cursor error.</returns>
    public async Task<Result<Page<ProductResponse>>> ListAsync(
        Guid? venueId,
        ProductStatus? status,
        string? cursor,
        int? limit,
        CancellationToken cancellationToken)
    {
        var afterId = Cursor.Decode(cursor);
        if (afterId.IsFailure)
        {
            return Result<Page<ProductResponse>>.Failure(afterId.Error);
        }

        var pageSize = PageLimits.Clamp(limit);

        var rows = await products
            .ListAsync(venueId, status, afterId.Value, pageSize + 1, cancellationToken)
            .ConfigureAwait(false);

        var hasMore = rows.Count > pageSize;
        var items = (hasMore ? rows.Take(pageSize) : rows).Select(ToResponse).ToList();

        var nextCursor = hasMore && items.Count > 0 ? Cursor.Encode(items[^1].Id) : null;

        return Result<Page<ProductResponse>>.Success(new Page<ProductResponse>(items, nextCursor));
    }

    /// <summary>Updates a product's descriptive fields.</summary>
    /// <param name="id">The product id.</param>
    /// <param name="request">The requested changes.</param>
    /// <param name="expectedRowVersion">Row version from the caller's <c>If-Match</c> header.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated product, or a validation, concurrency or not-found error.</returns>
    public async Task<Result<ProductResponse>> UpdateAsync(
        Guid id,
        UpdateProductRequest request,
        byte[] expectedRowVersion,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(expectedRowVersion);

        var product = await products.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (product is null)
        {
            return Result<ProductResponse>.Failure(ProductErrors.NotFound);
        }

        if (!product.RowVersion.AsSpan().SequenceEqual(expectedRowVersion))
        {
            return Result<ProductResponse>.Failure(ConcurrencyErrors.ETagStale);
        }

        var before = Snapshot(product);

        var update = product.Update(
            request.Name,
            request.Description,
            request.DefaultSlotCapacity,
            // Omitting it keeps the product's current duration rather than silently resetting it
            // to the default, which a PUT that does not mention the field must never do.
            request.HoldMinutes ?? product.HoldMinutes);
        if (update.IsFailure)
        {
            return Result<ProductResponse>.Failure(update.Error);
        }

        auditLog.Record(nameof(Product), product.Id.ToString(), "Updated", before, Snapshot(product));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<ProductResponse>.Success(ToResponse(product));
    }

    /// <summary>
    /// Publishes a product after checking it is sellable (spec section 12.6).
    /// </summary>
    /// <param name="id">The product id.</param>
    /// <param name="request">Optional details.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The published product, or the first unmet publish rule.</returns>
    /// <remarks>
    /// The expected number of orders can also be changed by publishing again. Leaving it out then changes nothing.
    /// No <c>If-Match</c>: publishing is a state transition, not a field edit, and it is
    /// idempotent. A retry after a dropped response must succeed rather than report a conflict.
    /// </remarks>
    public async Task<Result<ProductResponse>> PublishAsync(
        Guid id,
        PublishProductRequest? request,
        CancellationToken cancellationToken)
    {
        var product = await products.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (product is null)
        {
            return Result<ProductResponse>.Failure(ProductErrors.NotFound);
        }

        var before = Snapshot(product);

        if (request?.ExpectedOrdersPerSecond is { } expected && expected != product.ExpectedOrdersPerSecond)
        {
            var expect = product.Expect(expected);
            if (expect.IsFailure)
            {
                return Result<ProductResponse>.Failure(expect.Error);
            }

            if (product.Status == ProductStatus.Published)
            {
                auditLog.Record(nameof(Product), product.Id.ToString(), "Updated", before, Snapshot(product));
                await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        if (product.Status == ProductStatus.Published)
        {
            return Result<ProductResponse>.Success(ToResponse(product));
        }

        var facts = await readiness
            .GetAsync(id, timeProvider.GetUtcNow(), cancellationToken)
            .ConfigureAwait(false);

        var publish = product.Publish(facts);
        if (publish.IsFailure)
        {
            return Result<ProductResponse>.Failure(publish.Error);
        }

        // Publishing makes inventory sellable, so it is a sensitive action (invariant 9).
        auditLog.Record(
            nameof(Product),
            product.Id.ToString(),
            "Published",
            after: Snapshot(product));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<ProductResponse>.Success(ToResponse(product));
    }

    /// <summary>Archives a product. Existing tickets stay valid.</summary>
    /// <param name="id">The product id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The archived product, or not found.</returns>
    public async Task<Result<ProductResponse>> ArchiveAsync(Guid id, CancellationToken cancellationToken)
    {
        var product = await products.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (product is null)
        {
            return Result<ProductResponse>.Failure(ProductErrors.NotFound);
        }

        if (product.Status == ProductStatus.Archived)
        {
            return Result<ProductResponse>.Success(ToResponse(product));
        }

        var before = Snapshot(product);
        product.Archive();

        auditLog.Record(nameof(Product), product.Id.ToString(), "Archived", before, Snapshot(product));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<ProductResponse>.Success(ToResponse(product));
    }

    private static ProductResponse ToResponse(Product product) => new(
        product.Id,
        product.VenueId,
        product.Name,
        product.Kind,
        product.Description,
        product.DefaultSlotCapacity,
        product.HoldMinutes,
        product.Status,
        ETag.Format(product.RowVersion),
        product.ExpectedOrdersPerSecond);

    private static string Snapshot(Product product) =>
        $$"""
        {"name":{{Json(product.Name)}},"kind":"{{product.Kind}}","status":"{{product.Status}}","defaultSlotCapacity":{{product.DefaultSlotCapacity}},"expectedOrdersPerSecond":{{product.ExpectedOrdersPerSecond?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null"}}}
        """;

    private static string Json(string value) => System.Text.Json.JsonSerializer.Serialize(value);
}
