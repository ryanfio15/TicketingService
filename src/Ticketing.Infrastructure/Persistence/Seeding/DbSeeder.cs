using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Ticketing.Domain.Auditing;
using Ticketing.Domain.Organizations;
using Ticketing.Domain.Venues;

namespace Ticketing.Infrastructure.Persistence.Seeding;

/// <summary>
/// Provisions the single Phase 1 organization. Invoked explicitly by the API's <c>--seed</c>
/// switch, never on startup (ADR 0002).
/// </summary>
/// <remarks>
/// Not on startup because the API scales out horizontally: several instances starting together
/// would race, and startup seeding hides a write to the database inside what operators treat as
/// a read-only health event. An explicit switch makes provisioning a deliberate, observable
/// step that a deploy pipeline can run exactly once.
/// </remarks>
/// <param name="contextOptions">
/// Provider options registered by <c>AddDbContext</c>. The context is constructed here rather
/// than resolved from the container because it needs a <see cref="PlatformTenantContext"/>:
/// the registered <c>ITenantContext</c> reads an HTTP request that does not exist during
/// seeding, and an <c>IDbContextFactory</c> would resolve that same request-scoped service.
/// </param>
/// <param name="options">The organization to provision.</param>
/// <param name="timeProvider">Clock for the audit row. Never <c>DateTimeOffset.UtcNow</c>.</param>
/// <param name="logger">Log sink.</param>
public sealed class DbSeeder(
    DbContextOptions<TicketingDbContext> contextOptions,
    IOptions<SeedOptions> options,
    TimeProvider timeProvider,
    ILogger<DbSeeder> logger)
{
    /// <summary>Actor recorded on audit rows written by provisioning.</summary>
    public const string SeederActorId = "system:seeder";

    private readonly SeedOptions _options = options.Value;

    /// <summary>
    /// Provisions the configured organization if it does not already exist.
    /// </summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when a new organization was written, false when it already existed.</returns>
    public async Task<bool> SeedAsync(CancellationToken cancellationToken)
    {
        // Scoped to the organization being provisioned, so the query filter on Organization
        // matches the row we are looking for instead of hiding the table from itself.
        await using var context = new TicketingDbContext(
            contextOptions,
            new PlatformTenantContext(_options.OrganizationId));

        var existing = await context.Organizations
            .AsNoTracking()
            .FirstOrDefaultAsync(o => o.Id == _options.OrganizationId, cancellationToken)
            .ConfigureAwait(false);

        if (existing is not null)
        {
            SeederLog.AlreadyProvisioned(logger, existing.Id, existing.Name);

            // Converge rather than stop. The venue arrived after the organization did, so a
            // database seeded before that change has the organization and no venue -- and the
            // gate token points at the venue, so skipping here leaves every scan answering
            // WrongVenue on a developer machine that looks seeded.
            return await EnsureVenueAsync(context, cancellationToken).ConfigureAwait(false);
        }

        var organization = Organization.Provision(_options.OrganizationId, _options.OrganizationName);
        if (organization.IsFailure)
        {
            // A bad seed configuration is a deployment fault, not a business outcome.
            throw new InvalidOperationException(
                $"Seed configuration is invalid: {organization.Error.Code} {organization.Error.Message}");
        }

        // The audit trail must explain where the first row came from, so provisioning is
        // audited like any other sensitive action (CLAUDE.md invariant 9).
        var audit = AuditEntry.Record(
            organizationId: _options.OrganizationId,
            actorId: SeederActorId,
            entity: nameof(Organization),
            entityId: _options.OrganizationId.ToString(),
            action: "Provisioned",
            at: timeProvider.GetUtcNow(),
            after: $$"""{"name":"{{_options.OrganizationName}}","status":"Active"}""");

        if (audit.IsFailure)
        {
            throw new InvalidOperationException(
                $"Could not record provisioning audit: {audit.Error.Code} {audit.Error.Message}");
        }

        context.Organizations.Add(organization.Value);
        context.Venues.Add(BuildVenue());
        context.AuditEntries.Add(audit.Value);

        // One transaction: the organization and the audit row explaining it land together.
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        SeederLog.Provisioned(logger, organization.Value.Id, organization.Value.Name);
        return true;
    }

    /// <summary>Adds the pinned venue when it is missing.</summary>
    /// <returns>True when it wrote one.</returns>
    private async Task<bool> EnsureVenueAsync(
        TicketingDbContext context,
        CancellationToken cancellationToken)
    {
        var exists = await context.Venues
            .AsNoTracking()
            .AnyAsync(v => v.Id == _options.VenueId, cancellationToken)
            .ConfigureAwait(false);

        if (exists)
        {
            return false;
        }

        context.Venues.Add(BuildVenue());
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        SeederLog.VenueProvisioned(logger, _options.VenueId, _options.VenueName);

        return true;
    }

    /// <summary>
    /// The venue the development realm's gate staff are stationed at. Pinned for the same reason
    /// the organization is: the <c>venue_id</c> claim names it, and a claim pointing at a venue
    /// that does not exist makes every scan answer <c>WrongVenue</c> (spec section 10).
    /// </summary>
    private Venue BuildVenue()
    {
        var venue = Venue.Provision(
            _options.VenueId,
            _options.OrganizationId,
            _options.VenueName,
            _options.VenueTimeZoneId,
            maxCapacity: 1_000);

        if (venue.IsFailure)
        {
            throw new InvalidOperationException(
                $"Seed configuration is invalid: {venue.Error.Code} {venue.Error.Message}");
        }

        return venue.Value;
    }
}

/// <summary>Source-generated log messages for <see cref="DbSeeder"/> (CA1848).</summary>
internal static partial class SeederLog
{
    [LoggerMessage(
        EventId = 3001,
        Level = LogLevel.Information,
        Message = "Organization {OrganizationId} ({OrganizationName}) provisioned.")]
    public static partial void Provisioned(ILogger logger, Guid organizationId, string organizationName);

    [LoggerMessage(
        EventId = 3002,
        Level = LogLevel.Information,
        Message = "Organization {OrganizationId} ({OrganizationName}) already exists; nothing to do.")]
    public static partial void AlreadyProvisioned(ILogger logger, Guid organizationId, string organizationName);

    [LoggerMessage(
        EventId = 3003,
        Level = LogLevel.Information,
        Message = "Venue {VenueId} ({VenueName}) provisioned for gate staff.")]
    public static partial void VenueProvisioned(ILogger logger, Guid venueId, string venueName);
}
