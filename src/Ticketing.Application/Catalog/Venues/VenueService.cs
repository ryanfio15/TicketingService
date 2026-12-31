using Ticketing.Application.Abstractions;
using Ticketing.Application.Common;
using Ticketing.Contracts;
using Ticketing.Domain.Common;
using Ticketing.Domain.Venues;

namespace Ticketing.Application.Catalog.Venues;

/// <summary>
/// Venue administration (spec section 12). Controllers map a request to one call here.
/// </summary>
/// <param name="venues">Venue persistence.</param>
/// <param name="unitOfWork">Commit point.</param>
/// <param name="auditLog">Audit trail.</param>
/// <param name="tenantContext">The organization the caller acts for.</param>
public sealed class VenueService(
    IVenueRepository venues,
    IUnitOfWork unitOfWork,
    IAuditLog auditLog,
    ITenantContext tenantContext)
{
    /// <summary>Creates a venue.</summary>
    /// <param name="request">The requested venue.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The created venue, or a validation or conflict error.</returns>
    public async Task<Result<VenueResponse>> CreateAsync(
        CreateVenueRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The organization comes from the token, never the request body (invariant 7).
        var venue = Venue.Create(
            tenantContext.OrganizationId,
            request.Name,
            request.TimeZoneId,
            request.MaxCapacity);

        if (venue.IsFailure)
        {
            return Result<VenueResponse>.Failure(venue.Error);
        }

        // Checked after construction so a blank name reports NAME_REQUIRED rather than a
        // confusing uniqueness error about the empty string.
        if (await venues.NameExistsAsync(venue.Value.Name, null, cancellationToken).ConfigureAwait(false))
        {
            return Result<VenueResponse>.Failure(VenueErrors.NameTaken);
        }

        venues.Add(venue.Value);

        auditLog.Record(
            nameof(Venue),
            venue.Value.Id.ToString(),
            "Created",
            after: Snapshot(venue.Value));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<VenueResponse>.Success(ToResponse(venue.Value));
    }

    /// <summary>Reads one venue.</summary>
    /// <param name="id">The venue id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The venue, or <see cref="VenueErrors.NotFound"/>.</returns>
    public async Task<Result<VenueResponse>> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var venue = await venues.GetAsync(id, cancellationToken).ConfigureAwait(false);

        // Another organization's venue is reported as not found, not forbidden, so ids cannot
        // be probed (spec section 5). The query filter already makes this indistinguishable.
        return venue is null
            ? Result<VenueResponse>.Failure(VenueErrors.NotFound)
            : Result<VenueResponse>.Success(ToResponse(venue));
    }

    /// <summary>Reads a page of venues.</summary>
    /// <param name="cursor">Opaque cursor from a previous page, or null to start.</param>
    /// <param name="limit">Requested page size; clamped to the allowed range.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A page of venues, or a cursor error.</returns>
    public async Task<Result<Page<VenueResponse>>> ListAsync(
        string? cursor,
        int? limit,
        CancellationToken cancellationToken)
    {
        var afterId = Cursor.Decode(cursor);
        if (afterId.IsFailure)
        {
            return Result<Page<VenueResponse>>.Failure(afterId.Error);
        }

        var pageSize = PageLimits.Clamp(limit);

        // One extra row answers "is there another page" without a second COUNT query.
        var rows = await venues
            .ListAsync(afterId.Value, pageSize + 1, cancellationToken)
            .ConfigureAwait(false);

        var hasMore = rows.Count > pageSize;
        var items = (hasMore ? rows.Take(pageSize) : rows)
            .Select(ToResponse)
            .ToList();

        var nextCursor = hasMore && items.Count > 0
            ? Cursor.Encode(items[^1].Id)
            : null;

        return Result<Page<VenueResponse>>.Success(new Page<VenueResponse>(items, nextCursor));
    }

    /// <summary>Updates a venue's name and capacity.</summary>
    /// <param name="id">The venue id.</param>
    /// <param name="request">The requested changes.</param>
    /// <param name="expectedRowVersion">Row version from the caller's <c>If-Match</c> header.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated venue, or a validation, concurrency or not-found error.</returns>
    public async Task<Result<VenueResponse>> UpdateAsync(
        Guid id,
        UpdateVenueRequest request,
        byte[] expectedRowVersion,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(expectedRowVersion);

        var venue = await venues.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (venue is null)
        {
            return Result<VenueResponse>.Failure(VenueErrors.NotFound);
        }

        // Compare before mutating so a stale write is rejected without touching the entity.
        // The database check still happens at SaveChanges; this one turns the common case into
        // a clear 412 rather than a DbUpdateConcurrencyException surfacing from the commit.
        if (!venue.RowVersion.AsSpan().SequenceEqual(expectedRowVersion))
        {
            return Result<VenueResponse>.Failure(ConcurrencyErrors.ETagStale);
        }

        var before = Snapshot(venue);

        var rename = venue.Rename(request.Name);
        if (rename.IsFailure)
        {
            return Result<VenueResponse>.Failure(rename.Error);
        }

        if (await venues.NameExistsAsync(venue.Name, id, cancellationToken).ConfigureAwait(false))
        {
            return Result<VenueResponse>.Failure(VenueErrors.NameTaken);
        }

        var capacity = venue.ChangeMaxCapacity(request.MaxCapacity);
        if (capacity.IsFailure)
        {
            return Result<VenueResponse>.Failure(capacity.Error);
        }

        // A capacity change is a sensitive action and must be auditable (invariant 9).
        auditLog.Record(
            nameof(Venue),
            venue.Id.ToString(),
            "Updated",
            before,
            Snapshot(venue));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<VenueResponse>.Success(ToResponse(venue));
    }

    private static VenueResponse ToResponse(Venue venue) => new(
        venue.Id,
        venue.Name,
        venue.TimeZoneId,
        venue.MaxCapacity,
        ETag.Format(venue.RowVersion));

    private static string Snapshot(Venue venue) =>
        $$"""{"name":{{Json(venue.Name)}},"timeZoneId":{{Json(venue.TimeZoneId)}},"maxCapacity":{{venue.MaxCapacity}}}""";

    private static string Json(string value) =>
        System.Text.Json.JsonSerializer.Serialize(value);
}
