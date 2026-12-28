using Ticketing.Application.Abstractions;
using Ticketing.Application.Sharding;
using Ticketing.Domain.Common;
using Ticketing.Domain.Tickets;

namespace Ticketing.Application.Tickets;

/// <summary>Online validation at a gate (docs/design/phase1.md section 10).</summary>
/// <param name="redemptions">The atomic redemption statement.</param>
/// <param name="scans">Scan audit rows.</param>
/// <param name="signer">Barcode verification.</param>
/// <param name="tenantContext">The device's venue, from its token.</param>
/// <param name="router">Finds the database holding what is asked for.</param>
/// <param name="unitOfWork">Commits the audit row.</param>
/// <param name="metrics">Business metrics (spec section 13).</param>
/// <param name="timeProvider">Clock.</param>
public sealed class RedemptionService(
    ITicketRedemptionRepository redemptions,
    IRedemptionLog scans,
    ITicketSigner signer,
    ITenantContext tenantContext,
    IShardRouter router,
    IUnitOfWork unitOfWork,
    TicketingMetrics metrics,
    TimeProvider timeProvider)
{
    /// <summary>Scans a ticket.</summary>
    /// <param name="request">What the device read, and who read it.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// What the gate should do. Rejection is a normal outcome reported here, not an error:
    /// only a request that cannot be processed at all fails.
    /// </returns>
    public async Task<Result<RedemptionOutcome>> ScanAsync(
        RedeemRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var venueId = tenantContext.VenueId;
        if (venueId is null || venueId == Guid.Empty)
        {
            // Refused rather than admitted without the venue check. A token with no venue cannot
            // have the guard applied to it, and admitting anyway would let any gate in the
            // organization accept any venue's tickets (spec section 10).
            return Result<RedemptionOutcome>.Failure(TicketErrors.GateVenueRequired);
        }

        if (signer.ReadTicketId(request.Token) is { } ticketId)
        {
            await router.RouteToAsync(ticketId, cancellationToken).ConfigureAwait(false);
        }
        else if (TicketCode.From(request.Code) is { IsSuccess: true } typed)
        {
            await router
                .RouteToHolderAsync(ShardRecord.TicketCode, typed.Value.Value, cancellationToken)
                .ConfigureAwait(false);
        }

        var now = timeProvider.GetUtcNow();
        var resolved = await ResolveAsync(request, cancellationToken).ConfigureAwait(false);

        if (resolved.Outcome is not null)
        {
            return await RecordAsync(
                request, Guid.Empty, null, resolved.Outcome.Value, now, cancellationToken)
                .ConfigureAwait(false);
        }

        var code = resolved.Code!;
        var version = resolved.Version;

        if (request.DryRun)
        {
            // A check, not an admission. Takes the explain path deliberately: it answers the
            // same question without consuming an entry, which is the entire point of dryRun.
            var peek = await redemptions
                .FindForExplanationAsync(code, venueId.Value, cancellationToken)
                .ConfigureAwait(false);

            var dryResult = peek is null
                ? RedemptionResult.NotFound
                : Explain(peek, version, now);

            return await RecordAsync(
                request,
                peek?.OrganizationId ?? Guid.Empty,
                peek?.Id,
                dryResult,
                now,
                cancellationToken).ConfigureAwait(false);
        }

        var admitted = await redemptions
            .TryRedeemAsync(code, version, venueId.Value, now, cancellationToken)
            .ConfigureAwait(false);

        if (admitted is not null)
        {
            return await RecordAsync(
                request,
                admitted.OrganizationId,
                admitted.Id,
                RedemptionResult.Accepted,
                now,
                cancellationToken,
                admitted.MaxRedemptions - admitted.RedemptionCount,
                admitted.TicketTypeId).ConfigureAwait(false);
        }

        // Zero rows updated. A second lookup says why, and costs nothing on a path where nobody
        // is getting in anyway.
        var scanned = await redemptions
            .FindForExplanationAsync(code, venueId.Value, cancellationToken)
            .ConfigureAwait(false);

        var result = scanned is null ? RedemptionResult.NotFound : Explain(scanned, version, now);

        return await RecordAsync(
            request,
            scanned?.OrganizationId ?? Guid.Empty,
            scanned?.Id,
            result,
            now,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Works out which result explains a scan the admitting statement refused.
    /// </summary>
    /// <remarks>
    /// Ordered by what the holder most needs to hear. Status comes before the window, because
    /// "this was refunded" is more use than "this expired" for a ticket that is both; the venue
    /// check comes first of all, since a ticket at the wrong building is a different conversation
    /// from a ticket that is finished.
    /// </remarks>
    private static RedemptionResult Explain(ScannedTicket ticket, int version, DateTimeOffset now)
    {
        if (!ticket.AtThisVenue)
        {
            return RedemptionResult.WrongVenue;
        }

        if (ticket.Status == TicketStatus.Voided)
        {
            return RedemptionResult.Voided;
        }

        if (ticket.Status == TicketStatus.Refunded)
        {
            return RedemptionResult.Refunded;
        }

        if (ticket.Status == TicketStatus.Exchanged)
        {
            // The admission moved to the replacement ticket, so this one is for a slot its
            // holder no longer has.
            return RedemptionResult.WrongSlot;
        }

        if (version != ticket.Version)
        {
            return RedemptionResult.Superseded;
        }

        if (ticket.RedemptionCount >= ticket.MaxRedemptions)
        {
            return RedemptionResult.AlreadyRedeemed;
        }

        if (now < ticket.ValidFrom)
        {
            return RedemptionResult.NotYetValid;
        }

        if (now > ticket.ValidTo)
        {
            return RedemptionResult.Expired;
        }

        // Every condition the statement tests now holds, which means another scan won the race
        // between the update and this lookup. Reporting AlreadyRedeemed is the honest answer:
        // somebody was admitted on this ticket, just not this scan.
        return RedemptionResult.AlreadyRedeemed;
    }

    private async Task<Resolution> ResolveAsync(
        RedeemRequest request,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(request.Token))
        {
            var verified = await signer
                .VerifyAsync(request.Token, cancellationToken)
                .ConfigureAwait(false);

            if (verified.IsFailure)
            {
                return new Resolution(null, 0, RedemptionResult.InvalidSignature);
            }

            // The payload carries the ticket id rather than the code, so the code is read from
            // the ticket the id names. The signature is what makes that id trustworthy.
            var ticket = await redemptions
                .FindByIdForScanAsync(verified.Value.TicketId, cancellationToken)
                .ConfigureAwait(false);

            return ticket is null
                ? new Resolution(null, 0, RedemptionResult.NotFound)
                : new Resolution(ticket, verified.Value.Version, null);
        }

        var parsed = TicketCode.From(request.Code);

        return parsed.IsFailure
            ? new Resolution(null, 0, RedemptionResult.NotFound)
            : new Resolution(parsed.Value.Value, request.Version ?? 0, null);
    }

    private async Task<Result<RedemptionOutcome>> RecordAsync(
        RedeemRequest request,
        Guid organizationId,
        Guid? ticketId,
        RedemptionResult result,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        int? remaining = null,
        Guid? ticketTypeId = null)
    {
        var scanned = request.Token ?? request.Code;

        var row = Redemption.Record(
            organizationId,
            ticketId,
            scanned,
            result,
            request.DeviceId,
            request.Gate,
            request.DryRun,
            now);

        if (row.IsFailure)
        {
            return Result<RedemptionOutcome>.Failure(row.Error);
        }

        scans.Add(row.Value);

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // Recorded here rather than at each call site, so every outcome is counted exactly once
        // and a new refusal reason cannot be added without the dashboard seeing it. A dry run is
        // excluded: it is a device asking a question, not somebody at a gate.
        if (!request.DryRun)
        {
            metrics.Redemption(result.ToString());
        }

        var firstScan = ticketId is null || result != RedemptionResult.AlreadyRedeemed
            ? null
            : await scans.FindFirstAcceptedAsync(ticketId.Value, cancellationToken)
                .ConfigureAwait(false);

        return Result<RedemptionOutcome>.Success(new RedemptionOutcome(
            result,
            ticketId,
            ticketTypeId,
            remaining,
            firstScan?.ScannedAt,
            firstScan?.Gate));
    }

    private sealed record Resolution(string? Code, int Version, RedemptionResult? Outcome);
}
