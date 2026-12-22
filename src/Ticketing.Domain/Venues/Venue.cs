using Ticketing.Domain.Common;

namespace Ticketing.Domain.Venues;

/// <summary>
/// Where slots happen. The time zone is an IANA identifier and is applied only for display,
/// sales windows and report ranges; everything stored stays UTC (CLAUDE.md).
/// </summary>
public sealed class Venue : AggregateRoot
{
    private Venue(Guid id, Guid organizationId, string name, string timeZoneId, int maxCapacity)
        : base(id)
    {
        OrganizationId = organizationId;
        Name = name;
        TimeZoneId = timeZoneId;
        MaxCapacity = maxCapacity;
    }

    private Venue()
    {
    }

    /// <summary>Owning tenant. Enforced by an EF Core global query filter.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>Display name.</summary>
    public string Name { get; private set; } = string.Empty;

    /// <summary>IANA time zone identifier, e.g. <c>America/New_York</c>.</summary>
    public string TimeZoneId { get; private set; } = string.Empty;

    /// <summary>Building limit, used when validating slot capacity.</summary>
    public int MaxCapacity { get; private set; }

    /// <summary>
    /// The tax jurisdiction this venue sits in, or null when none is configured.
    /// </summary>
    /// <remarks>
    /// Spec section 7 prices tax at "a rate per venue jurisdiction", so the jurisdiction belongs
    /// to the place rather than to the product or the buyer: what is owed depends on where the
    /// event happens. An opaque key -- "US-NY", or whatever a tax provider expects -- rather than
    /// a rate, because the rate changes and the place does not.
    ///
    /// Null means untaxed, which is a real configuration. A venue with no jurisdiction set still
    /// sells; it just adds no tax line (ADR 0005).
    /// </remarks>
    public string? TaxJurisdiction { get; private set; }

    /// <summary>Sets or clears the venue's tax jurisdiction.</summary>
    /// <param name="jurisdiction">The jurisdiction key, or null to clear it.</param>
    /// <returns>Success, or a validation error.</returns>
    public Result SetTaxJurisdiction(string? jurisdiction)
    {
        var trimmed = jurisdiction?.Trim();
        if (trimmed is { Length: > 32 })
        {
            return Result.Failure(VenueErrors.TaxJurisdictionInvalid);
        }

        TaxJurisdiction = string.IsNullOrEmpty(trimmed) ? null : trimmed;

        return Result.Success();
    }

    /// <summary>Creates a venue.</summary>
    /// <param name="organizationId">Owning tenant. Must not be empty.</param>
    /// <param name="name">Display name. Required, at most 200 characters.</param>
    /// <param name="timeZoneId">IANA time zone identifier. Must resolve on this machine.</param>
    /// <param name="maxCapacity">Building limit. Must be greater than zero.</param>
    /// <returns>The venue, or a validation error.</returns>
    public static Result<Venue> Create(
        Guid organizationId,
        string? name,
        string? timeZoneId,
        int maxCapacity)
    {
        if (organizationId == Guid.Empty)
        {
            return Result<Venue>.Failure(VenueErrors.OrganizationRequired);
        }

        var trimmedName = name?.Trim();
        if (string.IsNullOrEmpty(trimmedName) || trimmedName.Length > 200)
        {
            return Result<Venue>.Failure(VenueErrors.NameRequired);
        }

        var trimmedZone = timeZoneId?.Trim();
        if (string.IsNullOrEmpty(trimmedZone) || !IsKnownTimeZone(trimmedZone))
        {
            return Result<Venue>.Failure(VenueErrors.TimeZoneInvalid);
        }

        if (maxCapacity <= 0)
        {
            return Result<Venue>.Failure(VenueErrors.CapacityInvalid);
        }

        return Result<Venue>.Success(
            new Venue(NewId(), organizationId, trimmedName, trimmedZone, maxCapacity));
    }

    /// <summary>Creates a venue with a chosen identity, for seeding.</summary>
    /// <param name="id">The identity to pin. Must not be empty.</param>
    /// <param name="organizationId">Owning tenant.</param>
    /// <param name="name">Display name.</param>
    /// <param name="timeZoneId">IANA time zone.</param>
    /// <param name="maxCapacity">Building limit.</param>
    /// <returns>The venue, or a validation error.</returns>
    /// <remarks>
    /// Separate from <see cref="Create"/>, and named for what it is, because choosing an
    /// entity's identity from outside is a provisioning concern rather than an ordinary one —
    /// the same reason <c>Organization.Provision</c> exists. A development realm issues gate
    /// staff a fixed <c>venue_id</c> claim, and the venue it names has to be this one or every
    /// scan reports WrongVenue.
    /// </remarks>
    public static Result<Venue> Provision(
        Guid id,
        Guid organizationId,
        string? name,
        string? timeZoneId,
        int maxCapacity)
    {
        if (id == Guid.Empty)
        {
            return Result<Venue>.Failure(VenueErrors.IdRequired);
        }

        var created = Create(organizationId, name, timeZoneId, maxCapacity);
        if (created.IsFailure)
        {
            return created;
        }

        created.Value.Id = id;

        return created;
    }

    /// <summary>Renames the venue.</summary>
    /// <param name="name">New display name.</param>
    /// <returns>Success, or a validation error.</returns>
    public Result Rename(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 200)
        {
            return Result.Failure(VenueErrors.NameRequired);
        }

        Name = trimmed;
        return Result.Success();
    }

    /// <summary>Changes the building limit.</summary>
    /// <param name="maxCapacity">New limit. Must be greater than zero.</param>
    /// <returns>Success, or a validation error.</returns>
    public Result ChangeMaxCapacity(int maxCapacity)
    {
        if (maxCapacity <= 0)
        {
            return Result.Failure(VenueErrors.CapacityInvalid);
        }

        MaxCapacity = maxCapacity;
        return Result.Success();
    }

    private static bool IsKnownTimeZone(string timeZoneId) =>
        TimeZoneInfo.TryFindSystemTimeZoneById(timeZoneId, out _);
}

/// <summary>Error codes raised by <see cref="Venue"/>.</summary>
public static class VenueErrors
{
    /// <summary>No owning organization was supplied.</summary>
    public static readonly Error OrganizationRequired = new(
        "VENUE_ORGANIZATION_REQUIRED",
        "A venue must belong to an organization.");

    /// <summary>The name was missing, blank, or too long.</summary>
    public static readonly Error NameRequired = new(
        "VENUE_NAME_REQUIRED",
        "Venue name is required and must be at most 200 characters.");

    /// <summary>The tax jurisdiction key was too long to store.</summary>
    public static readonly Error TaxJurisdictionInvalid = new(
        "VENUE_TAX_JURISDICTION_INVALID",
        "Tax jurisdiction must be at most 32 characters.");

    /// <summary>The time zone identifier was missing or not recognised.</summary>
    public static readonly Error TimeZoneInvalid = new(
        "VENUE_TIMEZONE_INVALID",
        "Venue time zone must be a valid IANA time zone identifier.");

    /// <summary>Capacity was zero or negative.</summary>
    public static readonly Error CapacityInvalid = new(
        "VENUE_CAPACITY_INVALID",
        "Venue maximum capacity must be greater than zero.");

    /// <summary>A provisioned venue was given no identity.</summary>
    public static readonly Error IdRequired = new(
        "VENUE_ID_REQUIRED",
        "A provisioned venue must have an identity.");

    /// <summary>No such venue in the caller's organization.</summary>
    public static readonly Error NotFound = new(
        "VENUE_NOT_FOUND",
        "No venue with that id exists.");

    /// <summary>Another venue in the organization already uses the name.</summary>
    public static readonly Error NameTaken = new(
        "VENUE_NAME_TAKEN",
        "Another venue in this organization already uses that name.");
}
