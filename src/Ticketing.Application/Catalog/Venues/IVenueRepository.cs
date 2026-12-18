using Ticketing.Application.Common;
using Ticketing.Domain.Venues;

namespace Ticketing.Application.Catalog.Venues;

/// <summary>
/// Persistence for the <see cref="Venue"/> aggregate.
/// </summary>
/// <remarks>
/// One interface per aggregate, not a generic repository (CLAUDE.md): the methods here are the
/// queries this module actually needs, so the SQL they imply is reviewable. Tenant scoping is
/// not a parameter — the implementation inherits it from the global query filter, so a caller
/// cannot ask for another organization's venues even by mistake.
/// </remarks>
public interface IVenueRepository
{
    /// <summary>Stages a new venue for insert.</summary>
    /// <param name="venue">The venue to add.</param>
    void Add(Venue venue);

    /// <summary>Loads a venue for modification.</summary>
    /// <param name="id">The venue id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The tracked venue, or null when it does not exist in this organization.</returns>
    Task<Venue?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Reads one page of venues, ordered by id.</summary>
    /// <param name="afterId">Exclusive lower bound from the cursor, or null to start.</param>
    /// <param name="limit">Maximum rows to return.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Up to <paramref name="limit"/> venues.</returns>
    Task<IReadOnlyList<Venue>> ListAsync(
        Guid? afterId,
        int limit,
        CancellationToken cancellationToken);

    /// <summary>Whether a venue with this name already exists in the organization.</summary>
    /// <param name="name">The candidate name.</param>
    /// <param name="excludingId">A venue to ignore, when renaming an existing one.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when the name is taken.</returns>
    Task<bool> NameExistsAsync(
        string name,
        Guid? excludingId,
        CancellationToken cancellationToken);
}
