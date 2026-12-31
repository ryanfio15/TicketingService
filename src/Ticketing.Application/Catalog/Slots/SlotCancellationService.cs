using System.Globalization;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Messaging;
using Ticketing.Application.Tickets;
using Ticketing.Contracts;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Common;
using Ticketing.Domain.Messaging;

namespace Ticketing.Application.Catalog.Slots;

/// <summary>Calling a slot off, and reading back how far the clean-up got (spec section 11).</summary>
/// <param name="slots">Slot persistence.</param>
/// <param name="cancellations">Cancellation persistence.</param>
/// <param name="tickets">Ticket counts, for the total the worker has to work through.</param>
/// <param name="outbox">Events, written in the same transaction (invariant 5).</param>
/// <param name="auditLog">Sensitive actions are audited (invariant 9).</param>
/// <param name="currentActor">Who cancelled it.</param>
/// <param name="unitOfWork">Commits the request.</param>
/// <param name="timeProvider">Clock.</param>
public sealed class SlotCancellationService(
    ISlotRepository slots,
    ISlotCancellationRepository cancellations,
    ITicketRepository tickets,
    IOutbox outbox,
    IAuditLog auditLog,
    ICurrentActor currentActor,
    IUnitOfWork unitOfWork,
    TimeProvider timeProvider)
{
    /// <summary>Cancels a slot and queues its clean-up.</summary>
    /// <param name="slotId">The occurrence that is not happening.</param>
    /// <param name="request">Why.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The cancellation's starting progress, or why it was refused.</returns>
    /// <remarks>
    /// <para>
    /// Returns 202, not 200: the slot really is cancelled when this returns — nothing more can be
    /// sold for it — but the voids and refunds are the worker's, in batches of 100. A sold-out
    /// show can carry thousands of admissions, and holding one transaction across thousands of
    /// provider calls would be both slow and unrecoverable at the first refusal.
    /// </para>
    /// <para>
    /// Idempotent. Cancelling an already-cancelled slot returns the existing progress rather than
    /// starting a second clean-up, which matters because the obvious reaction to a request that
    /// seems to be taking a while is to send it again.
    /// </para>
    /// </remarks>
    public async Task<Result<SlotCancellationResponse>> CancelAsync(
        Guid slotId,
        CancelSlotRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var slot = await slots.GetAsync(slotId, cancellationToken).ConfigureAwait(false);
        if (slot is null)
        {
            return Result<SlotCancellationResponse>.Failure(SlotErrors.NotFound);
        }

        var existing = await cancellations
            .FindBySlotAsync(slotId, cancellationToken)
            .ConfigureAwait(false);

        if (existing is not null)
        {
            return Result<SlotCancellationResponse>.Success(ToResponse(existing));
        }

        var live = await tickets.CountLiveForSlotAsync(slotId, cancellationToken).ConfigureAwait(false);

        var requestedAt = timeProvider.GetUtcNow();

        var cancellation = SlotCancellation.Request(
            slot.OrganizationId,
            slot.Id,
            request.Reason,
            currentActor.ActorId,
            live,
            requestedAt);

        if (cancellation.IsFailure)
        {
            return Result<SlotCancellationResponse>.Failure(cancellation.Error);
        }

        slot.Cancel();
        cancellations.Add(cancellation.Value);

        // Spec section 9.11: "A slot cancellation fans out to every channel that sold tickets for
        // it." Queued here, at the moment the slot stops selling, rather than when the last refund
        // settles -- a partner whose site is still offering seats needs to know now.
        outbox.Queue(
            slot.OrganizationId,
            "slot.cancelled",
            CancelledEvent(cancellation.Value, slot),
            EventAudience.SellersOf(slot.Id));

        auditLog.Record(
            nameof(Slot),
            slot.Id.ToString(),
            "Cancelled",
            after: CancelledEvent(cancellation.Value, slot));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<SlotCancellationResponse>.Success(ToResponse(cancellation.Value));
    }

    /// <summary>Reads a slot's cancellation progress.</summary>
    /// <param name="slotId">The cancelled slot.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The progress, or 404 when the slot was never cancelled.</returns>
    /// <remarks>
    /// Spec section 11: "Progress can be read back through the admin API." This is that read. An
    /// operator who has just cancelled a sold-out show will ask how far it has got, and a count in
    /// a log file is not an answer anybody can act on.
    /// </remarks>
    public async Task<Result<SlotCancellationResponse>> GetProgressAsync(
        Guid slotId,
        CancellationToken cancellationToken)
    {
        var cancellation = await cancellations
            .FindBySlotAsync(slotId, cancellationToken)
            .ConfigureAwait(false);

        return cancellation is null
            ? Result<SlotCancellationResponse>.Failure(SlotErrors.CancellationNotFound)
            : Result<SlotCancellationResponse>.Success(ToResponse(cancellation));
    }

    private static SlotCancellationResponse ToResponse(SlotCancellation cancellation) =>
        new(
            cancellation.SlotId,
            cancellation.Status,
            cancellation.Reason,
            cancellation.RequestedBy,
            cancellation.RequestedAt,
            cancellation.CompletedAt,
            cancellation.TicketCount,
            cancellation.VoidedCount,
            cancellation.RefundedOrderCount,
            cancellation.FailedRefundCount);

    private static string CancelledEvent(SlotCancellation cancellation, Slot slot) =>
        $$"""
        {"slotId":"{{slot.Id}}","productId":"{{slot.ProductId}}","organizationId":"{{slot.OrganizationId}}","startsAt":"{{slot.StartsAt.ToString("O", CultureInfo.InvariantCulture)}}","reason":{{Json(cancellation.Reason)}},"ticketCount":{{cancellation.TicketCount}},"cancelledAt":"{{cancellation.RequestedAt.ToString("O", CultureInfo.InvariantCulture)}}"}
        """;

    // The reason is free text an operator typed, so it is serialised rather than interpolated.
    private static string Json(string value) => System.Text.Json.JsonSerializer.Serialize(value);
}
