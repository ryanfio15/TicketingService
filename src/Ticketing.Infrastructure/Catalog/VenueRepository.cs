using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Catalog.Venues;
using Ticketing.Domain.Venues;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Catalog;

/// <summary>
/// EF Core implementation of <see cref="IVenueRepository"/>.
/// </summary>
/// <remarks>
/// Every query here runs through <see cref="TicketingDbContext"/>'s global query filter, so
/// organization scoping is applied whether or not this code remembers to. No method takes an
/// organization id for that reason: there is nothing a caller could usefully pass.
/// </remarks>
/// <param name="context">The write-side context.</param>
internal sealed class VenueRepository(TicketingDbContext context) : IVenueRepository
{
    /// <inheritdoc />
    public void Add(Venue venue) => context.Venues.Add(venue);

    /// <inheritdoc />
    public Task<Venue?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        context.Venues.FirstOrDefaultAsync(v => v.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Venue>> ListAsync(
        Guid? afterId,
        int limit,
        CancellationToken cancellationToken)
    {
        var query = context.Venues.AsNoTracking();

        // Seek rather than skip. SQL Server compares uniqueidentifier by its last six bytes
        // first, which is not chronological, but it is a total order and that is all a cursor
        // needs (ADR 0001).
        if (afterId is not null)
        {
            query = query.Where(v => v.Id > afterId.Value);
        }

        return await query
            .OrderBy(v => v.Id)
            .Take(limit)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<bool> NameExistsAsync(
        string name,
        Guid? excludingId,
        CancellationToken cancellationToken) =>
        context.Venues
            .AsNoTracking()
            .Where(v => v.Name == name)
            .Where(v => excludingId == null || v.Id != excludingId.Value)
            .AnyAsync(cancellationToken);
}
