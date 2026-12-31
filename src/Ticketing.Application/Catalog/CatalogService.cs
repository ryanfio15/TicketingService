using Ticketing.Application.Catalog.Products;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Application.Catalog.TicketTypes;
using Ticketing.Application.Catalog.Venues;
using Ticketing.Application.Common;
using Ticketing.Contracts;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Common;

namespace Ticketing.Application.Catalog;

/// <summary>
/// What a shopper may read: published products, the occurrences of them that are still to come,
/// and the tickets on sale for those (ADR 0029).
/// </summary>
/// <remarks>
/// <para>
/// This exists as its own use case rather than as a flag on the administrative ones because the
/// rule it enforces — nothing unpublished, nothing cancelled, nothing withdrawn — is the whole
/// point of it. Put in a controller, that rule would be one forgotten parameter away from
/// publishing an organization's draft products, and a controller is not where this codebase
/// keeps rules.
/// </para>
/// <para>
/// It reads through the administrative repositories rather than adding its own, so the tenant
/// filter and shard routing that protect every other read protect this one unchanged.
/// </para>
/// </remarks>
/// <param name="products">Product persistence.</param>
/// <param name="slots">Slot persistence.</param>
/// <param name="ticketTypes">Ticket type persistence.</param>
/// <param name="venues">Venue persistence, for the name and time zone a storefront has to show.</param>
/// <param name="timeProvider">Clock, for deciding what is still to come and what is on sale now.</param>
public sealed class CatalogService(
    IProductRepository products,
    ISlotRepository slots,
    ITicketTypeRepository ticketTypes,
    IVenueRepository venues,
    TimeProvider timeProvider)
{
    /// <summary>Lists what is on sale, in the order the products were created.</summary>
    /// <param name="cursor">Cursor from a previous page, or null for the first.</param>
    /// <param name="limit">Page size, clamped to the usual maximum.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>One page of published products.</returns>
    public async Task<Result<Page<CatalogProductResponse>>> ListProductsAsync(
        string? cursor,
        int? limit,
        CancellationToken cancellationToken)
    {
        var afterId = Cursor.Decode(cursor);
        if (afterId.IsFailure)
        {
            return Result<Page<CatalogProductResponse>>.Failure(afterId.Error);
        }

        var pageSize = PageLimits.Clamp(limit);
        var rows = await products
            .ListAsync(
                venueId: null,

                // The filter that makes this endpoint safe. Everything else here is presentation.
                status: ProductStatus.Published,
                afterId: afterId.Value,
                limit: pageSize + 1,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        var hasMore = rows.Count > pageSize;
        var page = (hasMore ? rows.Take(pageSize) : rows).ToList();
        var items = new List<CatalogProductResponse>(page.Count);

        foreach (var product in page)
        {
            var described = await DescribeAsync(product, cancellationToken).ConfigureAwait(false);
            if (described is not null)
            {
                items.Add(described);
            }
        }

        return Result<Page<CatalogProductResponse>>.Success(
            new Page<CatalogProductResponse>(
                items,
                hasMore && page.Count > 0 ? Cursor.Encode(page[^1].Id) : null));
    }

    /// <summary>Reads one published product.</summary>
    /// <param name="id">The product id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The product, or not-found when it is not published.</returns>
    /// <remarks>
    /// A draft or archived product answers exactly as a non-existent one does. Saying "this
    /// exists but you may not see it" would tell a stranger that an organization is preparing
    /// something, which is not theirs to know.
    /// </remarks>
    public async Task<Result<CatalogProductResponse>> GetProductAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        var product = await products.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (product is null || product.Status != ProductStatus.Published)
        {
            return Result<CatalogProductResponse>.Failure(ProductErrors.NotFound);
        }

        var described = await DescribeAsync(product, cancellationToken).ConfigureAwait(false);

        return described is null
            ? Result<CatalogProductResponse>.Failure(ProductErrors.NotFound)
            : Result<CatalogProductResponse>.Success(described);
    }

    /// <summary>Lists a published product's occurrences that are still to come.</summary>
    /// <param name="productId">The product.</param>
    /// <param name="cursor">Cursor from a previous page, or null for the first.</param>
    /// <param name="limit">Page size, clamped to the usual maximum.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>One page of slots, soonest first.</returns>
    public async Task<Result<Page<CatalogSlotResponse>>> ListSlotsAsync(
        Guid productId,
        string? cursor,
        int? limit,
        CancellationToken cancellationToken)
    {
        var product = await products.GetAsync(productId, cancellationToken).ConfigureAwait(false);
        if (product is null || product.Status != ProductStatus.Published)
        {
            return Result<Page<CatalogSlotResponse>>.Failure(ProductErrors.NotFound);
        }

        var after = Cursor.DecodeTimestamped(cursor);
        if (after.IsFailure)
        {
            return Result<Page<CatalogSlotResponse>>.Failure(after.Error);
        }

        var now = timeProvider.GetUtcNow();
        var pageSize = PageLimits.Clamp(limit);

        // From now rather than from the start of the range: a storefront has no use for last
        // week, and asking the database for it would page through it before reaching anything
        // sellable.
        var rows = await slots
            .ListAsync(productId, now, null, after.Value, pageSize + 1, cancellationToken)
            .ConfigureAwait(false);

        var hasMore = rows.Count > pageSize;
        var page = (hasMore ? rows.Take(pageSize) : rows).ToList();

        var items = page
            .Where(slot => slot.Status == SlotStatus.Scheduled)
            .Select(slot => new CatalogSlotResponse(
                slot.Id,
                slot.StartsAt,
                slot.EndsAt,
                slot.SalesOpenAt,
                slot.SalesCloseAt,
                IsOnSaleNow: (slot.SalesOpenAt is null || slot.SalesOpenAt <= now)
                             && slot.SalesCloseAt > now))
            .ToList();

        return Result<Page<CatalogSlotResponse>>.Success(
            new Page<CatalogSlotResponse>(
                items,
                hasMore && page.Count > 0 ? Cursor.Encode(page[^1].StartsAt, page[^1].Id) : null));
    }

    /// <summary>Lists the tickets on sale for a published product.</summary>
    /// <param name="productId">The product.</param>
    /// <param name="cursor">Cursor from a previous page, or null for the first.</param>
    /// <param name="limit">Page size, clamped to the usual maximum.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>One page of active ticket types.</returns>
    public async Task<Result<Page<CatalogTicketTypeResponse>>> ListTicketTypesAsync(
        Guid productId,
        string? cursor,
        int? limit,
        CancellationToken cancellationToken)
    {
        var product = await products.GetAsync(productId, cancellationToken).ConfigureAwait(false);
        if (product is null || product.Status != ProductStatus.Published)
        {
            return Result<Page<CatalogTicketTypeResponse>>.Failure(ProductErrors.NotFound);
        }

        var afterId = Cursor.Decode(cursor);
        if (afterId.IsFailure)
        {
            return Result<Page<CatalogTicketTypeResponse>>.Failure(afterId.Error);
        }

        var pageSize = PageLimits.Clamp(limit);
        var rows = await ticketTypes
            .ListAsync(productId, afterId.Value, pageSize + 1, cancellationToken)
            .ConfigureAwait(false);

        var hasMore = rows.Count > pageSize;
        var page = (hasMore ? rows.Take(pageSize) : rows).ToList();

        // Inactive ones are filtered here rather than in SQL because the repository is shared with
        // the administrative surface, which has to see them. The page may therefore come back
        // short, which is why the cursor is taken from the last row read and not the last shown.
        var items = page
            .Where(type => type.IsActive)
            .Select(type => new CatalogTicketTypeResponse(
                type.Id,
                type.Code,
                type.Name,
                MoneyDto.From(type.BasePrice),
                type.MinPerOrder,
                type.MaxPerOrder))
            .ToList();

        return Result<Page<CatalogTicketTypeResponse>>.Success(
            new Page<CatalogTicketTypeResponse>(
                items,
                hasMore && page.Count > 0 ? Cursor.Encode(page[^1].Id) : null));
    }

    private async Task<CatalogProductResponse?> DescribeAsync(
        Product product,
        CancellationToken cancellationToken)
    {
        var venue = await venues.GetAsync(product.VenueId, cancellationToken).ConfigureAwait(false);

        // A published product whose venue cannot be read is not something to guess about: the
        // time zone is what makes its times mean anything, and a storefront showing them without
        // one would be showing the wrong evening.
        return venue is null
            ? null
            : new CatalogProductResponse(
                product.Id,
                product.Name,
                product.Kind,
                product.Description,
                product.VenueId,
                venue.Name,
                venue.TimeZoneId);
    }
}
