using Ticketing.Application.Abstractions;
using Ticketing.Application.Sharding;
using Ticketing.Domain.Common;
using Ticketing.Domain.Tickets;

namespace Ticketing.Application.Tickets;

/// <summary>
/// Scans a device queued while offline (docs/design/phase1.md section 10).
/// </summary>
/// <param name="redemptions">The atomic redemption statement.</param>
/// <param name="scans">Scan audit rows.</param>
/// <param name="signer">Barcode verification.</param>
/// <param name="tenantContext">The device's venue, from its token.</param>
/// <param name="router">Finds the database holding what is asked for.</param>
/// <param name="unitOfWork">Commits the audit rows.</param>
public sealed class BatchRedemptionService(
    ITicketRedemptionRepository redemptions,
    IRedemptionLog scans,
    ITicketSigner signer,
    ITenantContext tenantContext,
    IShardRouter router,
    IUnitOfWork unitOfWork)
{
    /// <summary>Applies a batch of offline scans.</summary>
    /// <param name="request">What the device read, and which device read it.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>One outcome per uploaded scan, in the order they were sent.</returns>
    /// <remarks>
    /// <para>
    /// Spec section 10: "If two offline gates admitted the same ticket, the earliest scan wins and
    /// the duplicate is flagged in the redemption report." Within a batch that is enforced by
    /// applying the scans in <see cref="OfflineScan.ScannedAt"/> order rather than upload order,
    /// so a device that queued its scans out of sequence still gets the right answer.
    /// </para>
    /// <para>
    /// <strong>Across batches it is enforced only as far as it honestly can be.</strong> If
    /// another device already uploaded an admission for the same ticket, this scan is flagged as
    /// a duplicate even when its own timestamp is earlier. Re-attributing an admission after the
    /// fact would rewrite a gate report somebody may already have read, and the device clocks
    /// those timestamps come from are not synchronised anyway. The scan is still recorded with
    /// its own time, so the report shows both and a human can see which gate was first.
    /// </para>
    /// </remarks>
    public async Task<Result<RedeemBatchResponse>> UploadAsync(
        RedeemBatchRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.DeviceId))
        {
            return Result<RedeemBatchResponse>.Failure(TicketErrors.DeviceRequired);
        }

        if (tenantContext.VenueId is not { } venueId || venueId == Guid.Empty)
        {
            return Result<RedeemBatchResponse>.Failure(TicketErrors.GateVenueRequired);
        }

        var uploaded = request.Scans ?? [];
        var outcomes = new BatchScanOutcome?[uploaded.Count];

        // Earliest first, so the batch's own ordering decides who got in rather than whichever
        // scan the device happened to serialise first.
        var ordered = uploaded
            .Select((scan, index) => (Scan: scan, Index: index))
            .OrderBy(entry => entry.Scan.ScannedAt)
            .ToList();

        foreach (var (scan, index) in ordered)
        {
            await RouteAsync(scan, cancellationToken).ConfigureAwait(false);

            outcomes[index] = await ApplyAsync(scan, request.DeviceId, venueId, cancellationToken)
                .ConfigureAwait(false);
        }

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var answers = outcomes.Select(o => o!).ToList();

        return Result<RedeemBatchResponse>.Success(new RedeemBatchResponse(
            answers.Count(o => o.Result == RedemptionResult.Accepted),
            answers.Count(o => o.Duplicate),
            answers.Count(o => o.Result != RedemptionResult.Accepted && !o.Duplicate),
            answers));
    }

    /// <summary>
    /// Moves to the database holding the scanned ticket. Scan records are saved before leaving the
    /// one they belong to.
    /// </summary>
    private async Task RouteAsync(OfflineScan scan, CancellationToken cancellationToken)
    {
        if (signer.ReadTicketId(scan.Token) is { } ticketId)
        {
            if (!await router.IsHereAsync(ticketId, cancellationToken).ConfigureAwait(false))
            {
                await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await router.RouteToAsync(ticketId, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (TicketCode.From(scan.Code) is { IsSuccess: true } typed)
        {
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await router
                .RouteToHolderAsync(ShardRecord.TicketCode, typed.Value.Value, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<BatchScanOutcome> ApplyAsync(
        OfflineScan scan,
        string deviceId,
        Guid venueId,
        CancellationToken cancellationToken)
    {
        var identifier = scan.Token ?? scan.Code;
        var resolved = await ResolveAsync(scan, cancellationToken).ConfigureAwait(false);

        if (resolved.Outcome is { } refusal)
        {
            Record(Guid.Empty, null, identifier, refusal, deviceId, scan);

            return new BatchScanOutcome(identifier, refusal, null, Duplicate: false);
        }

        var admitted = await redemptions
            .TryRedeemAsync(resolved.Code!, resolved.Version, venueId, scan.ScannedAt, cancellationToken)
            .ConfigureAwait(false);

        if (admitted is not null)
        {
            Record(
                admitted.OrganizationId,
                admitted.Id,
                identifier,
                RedemptionResult.Accepted,
                deviceId,
                scan);

            return new BatchScanOutcome(
                identifier, RedemptionResult.Accepted, admitted.Id, Duplicate: false);
        }

        var ticket = await redemptions
            .FindForExplanationAsync(resolved.Code!, venueId, cancellationToken)
            .ConfigureAwait(false);

        var result = ticket is null
            ? RedemptionResult.NotFound
            : Explain(ticket, resolved.Version, scan.ScannedAt);

        // A duplicate is specifically "somebody already got in on this", which is the thing the
        // redemption report has to surface. Expired or wrong-venue are refusals, not duplicates.
        var duplicate = result == RedemptionResult.AlreadyRedeemed;

        Record(ticket?.OrganizationId ?? Guid.Empty, ticket?.Id, identifier, result, deviceId, scan);

        return new BatchScanOutcome(identifier, result, ticket?.Id, duplicate);
    }

    private static RedemptionResult Explain(ScannedTicket ticket, int version, DateTimeOffset at)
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

        if (at < ticket.ValidFrom)
        {
            return RedemptionResult.NotYetValid;
        }

        return at > ticket.ValidTo ? RedemptionResult.Expired : RedemptionResult.AlreadyRedeemed;
    }

    private async Task<Resolution> ResolveAsync(
        OfflineScan scan,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(scan.Token))
        {
            var verified = await signer
                .VerifyAsync(scan.Token, cancellationToken)
                .ConfigureAwait(false);

            if (verified.IsFailure)
            {
                return new Resolution(null, 0, RedemptionResult.InvalidSignature);
            }

            var code = await redemptions
                .FindByIdForScanAsync(verified.Value.TicketId, cancellationToken)
                .ConfigureAwait(false);

            return code is null
                ? new Resolution(null, 0, RedemptionResult.NotFound)
                : new Resolution(code, verified.Value.Version, null);
        }

        var parsed = TicketCode.From(scan.Code);

        return parsed.IsFailure
            ? new Resolution(null, 0, RedemptionResult.NotFound)
            : new Resolution(parsed.Value.Value, scan.Version ?? 0, null);
    }

    private void Record(
        Guid organizationId,
        Guid? ticketId,
        string? scannedCode,
        RedemptionResult result,
        string deviceId,
        OfflineScan scan)
    {
        // Recorded with the device's own timestamp, not the upload time: a gate report that said
        // every offline scan happened at the moment of reconnection would be useless.
        var row = Redemption.Record(
            organizationId,
            ticketId,
            scannedCode,
            result,
            deviceId,
            scan.Gate,
            dryRun: false,
            scan.ScannedAt);

        if (row.IsSuccess)
        {
            scans.Add(row.Value);
        }
    }

    private sealed record Resolution(string? Code, int Version, RedemptionResult? Outcome);
}
