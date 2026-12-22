using Ticketing.Domain.Tickets;

namespace Ticketing.Application.Tickets;

/// <summary>A ticket as the admitting statement left it.</summary>
/// <param name="Id">The ticket.</param>
/// <param name="OrganizationId">Its tenant.</param>
/// <param name="TicketTypeId">Its admission category, for the gate's display.</param>
/// <param name="SlotId">The slot admitted to.</param>
/// <param name="RedemptionCount">Entries used, including this one.</param>
/// <param name="MaxRedemptions">Entries allowed in total.</param>
public sealed record RedeemedTicket(
    Guid Id,
    Guid OrganizationId,
    Guid TicketTypeId,
    Guid SlotId,
    int RedemptionCount,
    int MaxRedemptions);

/// <summary>A ticket as found while explaining a scan that admitted nobody.</summary>
/// <param name="Id">The ticket.</param>
/// <param name="OrganizationId">Its tenant.</param>
/// <param name="TicketTypeId">Its admission category.</param>
/// <param name="SlotId">The slot it admits to.</param>
/// <param name="Status">Its lifecycle state.</param>
/// <param name="Version">Which issue is current.</param>
/// <param name="RedemptionCount">Entries used.</param>
/// <param name="MaxRedemptions">Entries allowed.</param>
/// <param name="ValidFrom">Start of its entry window.</param>
/// <param name="ValidTo">End of its entry window.</param>
/// <param name="AtThisVenue">Whether its slot belongs to the scanning device's venue.</param>
public sealed record ScannedTicket(
    Guid Id,
    Guid OrganizationId,
    Guid TicketTypeId,
    Guid SlotId,
    TicketStatus Status,
    int Version,
    int RedemptionCount,
    int MaxRedemptions,
    DateTimeOffset ValidFrom,
    DateTimeOffset ValidTo,
    bool AtThisVenue);

/// <summary>
/// The redemption statement, kept apart from <see cref="ITicketRepository"/> because it is the
/// hot path (CLAUDE.md invariant 2, docs/design/phase1.md section 10).
/// </summary>
/// <remarks>
/// Dapper rather than EF Core, and cross-tenant by necessity: a gate presents a code and a venue,
/// and which organization owns the ticket is something the statement discovers rather than
/// something the caller may assert. The venue comes from the device's token, so a scan can only
/// ever admit at the venue the device is stationed at (ADR 0007's rule applied to a new path).
/// </remarks>
public interface ITicketRedemptionRepository
{
    /// <summary>Admits a ticket if every condition holds, in one statement.</summary>
    /// <param name="code">The admission code.</param>
    /// <param name="version">The issue the holder presented.</param>
    /// <param name="venueId">The venue the scanning device is stationed at.</param>
    /// <param name="now">The scan instant.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The ticket when it admitted, or null when it did not.</returns>
    Task<RedeemedTicket?> TryRedeemAsync(
        string code,
        int version,
        Guid venueId,
        DateTimeOffset now,
        CancellationToken cancellationToken);

    /// <summary>Reads the admission code for a ticket a verified payload named.</summary>
    /// <param name="ticketId">The ticket id from the payload.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Its code, or null when no such ticket exists.</returns>
    /// <remarks>
    /// The payload carries the ticket id, not the code, so a verified scan still has to resolve
    /// one. Trustworthy because the signature already vouched for the id (ADR 0008).
    /// </remarks>
    Task<string?> FindByIdForScanAsync(Guid ticketId, CancellationToken cancellationToken);

    /// <summary>Finds a ticket by code, to explain a scan that admitted nobody.</summary>
    /// <param name="code">The admission code.</param>
    /// <param name="venueId">The venue the scanning device is stationed at.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The ticket, or null when no ticket carries that code.</returns>
    Task<ScannedTicket?> FindForExplanationAsync(
        string code,
        Guid venueId,
        CancellationToken cancellationToken);
}
