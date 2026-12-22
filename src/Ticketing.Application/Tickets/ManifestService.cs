using Ticketing.Application.Abstractions;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Domain.Common;
using Ticketing.Domain.Tickets;

namespace Ticketing.Application.Tickets;

/// <summary>
/// What a scanner downloads before the doors open (docs/design/phase1.md section 10).
/// </summary>
/// <param name="tickets">Ticket reads.</param>
/// <param name="slots">Slot lookup, so a manifest for another venue's slot is a 404.</param>
/// <param name="keys">The organization's verification keys.</param>
/// <param name="tenantContext">The device's venue, from its token.</param>
/// <param name="timeProvider">Clock, for the delta watermark.</param>
public sealed class ManifestService(
    ITicketRepository tickets,
    ISlotRepository slots,
    ISigningKeyReader keys,
    ITenantContext tenantContext,
    TimeProvider timeProvider)
{
    /// <summary>Builds a slot's manifest, or the part of it that has changed.</summary>
    /// <param name="slotId">The slot being worked.</param>
    /// <param name="since">
    /// Only include tickets changed at or after this instant. Null for the whole slot, which is
    /// what a scanner asks for once, before doors.
    /// </param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The manifest, or why it was refused.</returns>
    /// <remarks>
    /// Scoped to the device's venue, like redemption itself: a scanner stationed at one building
    /// has no business downloading another's admission list, and the list includes enough to
    /// admit people offline.
    /// </remarks>
    public async Task<Result<SlotManifest>> GetAsync(
        Guid slotId,
        DateTimeOffset? since,
        CancellationToken cancellationToken)
    {
        if (tenantContext.VenueId is not { } venueId || venueId == Guid.Empty)
        {
            return Result<SlotManifest>.Failure(TicketErrors.GateVenueRequired);
        }

        var slot = await slots.GetAsync(slotId, cancellationToken).ConfigureAwait(false);
        if (slot is null)
        {
            return Result<SlotManifest>.Failure(TicketErrors.NotFound);
        }

        var atThisVenue = await slots
            .IsAtVenueAsync(slotId, venueId, cancellationToken)
            .ConfigureAwait(false);

        if (!atThisVenue)
        {
            // A 404 rather than a 403, like every other cross-tenant read: a device should not
            // learn that a slot exists elsewhere by asking about it.
            return Result<SlotManifest>.Failure(TicketErrors.NotFound);
        }

        var asOf = timeProvider.GetUtcNow();

        var rows = await tickets
            .ListForManifestAsync(slotId, since, cancellationToken)
            .ConfigureAwait(false);

        var published = await keys
            .ListForOrganizationAsync(tenantContext.OrganizationId, cancellationToken)
            .ConfigureAwait(false);

        return Result<SlotManifest>.Success(new SlotManifest(
            slotId,
            [.. published.Select(k => new ManifestKey(
                k.KeyId,
                Convert.ToBase64String(k.PublicKey),
                k.RetiredAt))],
            [.. rows.Select(t => new ManifestTicket(
                t.Id,
                t.Version,
                t.Status,
                t.RedemptionCount,
                t.MaxRedemptions,
                t.ValidFrom,
                t.ValidTo,
                t.UpdatedAt))],
            asOf));
    }
}
