using Ticketing.Application.Abstractions;
using Ticketing.Application.Catalog.Products;
using Ticketing.Application.Catalog.Venues;
using Ticketing.Application.Common;
using Ticketing.Application.Inventory;
using Ticketing.Application.Messaging;
using Ticketing.Application.Tickets;
using Ticketing.Contracts;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Common;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Messaging;
using Ticketing.Domain.Venues;
using Ticketing.Domain.Webhooks;

namespace Ticketing.Application.Catalog.Slots;

/// <summary>
/// Slot administration: bulk creation from a recurrence rule, range reads, and corrections to
/// one occurrence (spec section 12.4).
/// </summary>
/// <param name="slots">Slot persistence.</param>
/// <param name="products">Product persistence, for the owning product's state and venue.</param>
/// <param name="venues">Venue persistence, for the time zone local times are read in.</param>
/// <param name="pools">Inventory pool persistence, so every new slot has units to sell.</param>
/// <param name="tickets">Ticket persistence, so sold tickets move with their slot.</param>
/// <param name="outbox">Events, in the same transaction (invariant 5).</param>
/// <param name="unitOfWork">Commit point.</param>
/// <param name="auditLog">Audit trail.</param>
/// <param name="tenantContext">The organization the caller acts for.</param>
/// <param name="timeProvider">Clock.</param>
public sealed class SlotService(
    ISlotRepository slots,
    IProductRepository products,
    IVenueRepository venues,
    IInventoryPoolRepository pools,
    ITicketRepository tickets,
    IOutbox outbox,
    IUnitOfWork unitOfWork,
    IAuditLog auditLog,
    ITenantContext tenantContext,
    TimeProvider timeProvider)
{
    /// <summary>Creates a product's slots in bulk from a recurrence rule.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="request">The recurrence rule.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>How many slots were created, or a validation, conflict or not-found error.</returns>
    /// <remarks>
    /// All or nothing. If any generated start already has a slot the whole batch is refused,
    /// so re-running a rule reports a conflict rather than silently doubling the run. An
    /// operator extending a run narrows the date range instead.
    /// </remarks>
    public async Task<Result<CreateSlotsResponse>> CreateAsync(
        Guid productId,
        CreateSlotsRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var context = await LoadProductContextAsync(productId, cancellationToken)
            .ConfigureAwait(false);

        if (context.IsFailure)
        {
            return Result<CreateSlotsResponse>.Failure(context.Error);
        }

        var (product, venue) = context.Value;

        // Validated when the venue was created, so a failure here means the row was tampered
        // with or the machine's time zone database lost an entry.
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(venue.TimeZoneId, out var timeZone))
        {
            return Result<CreateSlotsResponse>.Failure(VenueErrors.TimeZoneInvalid);
        }

        var recurrence = new SlotRecurrence(
            request.StartDate,
            request.EndDate,
            request.FirstStartTime,
            request.LastStartTime,
            request.IntervalMinutes,
            request.DurationMinutes,
            request.DaysOfWeek is null ? new HashSet<DayOfWeek>() : [.. request.DaysOfWeek],
            request.SalesOpenMinutesBeforeStart,
            request.SalesCloseMinutesBeforeStart);

        var occurrences = recurrence.Expand(timeZone);
        if (occurrences.IsFailure)
        {
            return Result<CreateSlotsResponse>.Failure(occurrences.Error);
        }

        var starts = occurrences.Value.Select(o => o.StartsAt).ToList();

        var clashes = await slots
            .ExistingStartsAsync(productId, starts, cancellationToken)
            .ConfigureAwait(false);

        if (clashes.Count > 0)
        {
            return Result<CreateSlotsResponse>.Failure(SlotErrors.AlreadyExists);
        }

        var created = new List<Slot>(occurrences.Value.Count);
        foreach (var occurrence in occurrences.Value)
        {
            var slot = Slot.Create(
                tenantContext.OrganizationId,
                productId,
                occurrence.StartsAt,
                occurrence.EndsAt,
                occurrence.SalesOpenAt,
                occurrence.SalesCloseAt);

            if (slot.IsFailure)
            {
                // One unusable occurrence fails the batch: a partial run would leave gaps an
                // operator could not see without reading every slot back.
                return Result<CreateSlotsResponse>.Failure(slot.Error);
            }

            created.Add(slot.Value);
        }

        slots.AddRange(created);

        // Every slot gets its shared pool in the same transaction. A slot that exists without a
        // pool is unsellable in a way nobody can see: the hold statement finds no row and reports
        // "sold out" for a slot whose capacity was never set. Opening the pool here means the two
        // cannot come apart, because the unit of work commits them together.
        var opened = new List<InventoryPool>(created.Count);
        foreach (var slot in created)
        {
            var pool = InventoryPool.Open(
                tenantContext.OrganizationId,
                slot.Id,
                product.DefaultSlotCapacity);

            if (pool.IsFailure)
            {
                return Result<CreateSlotsResponse>.Failure(pool.Error);
            }

            opened.Add(pool.Value);
        }

        pools.AddRange(opened);

        // One audit row for the batch, not 2,000. The rule and the resulting range are what an
        // auditor needs; the slots themselves are readable from the slot endpoints.
        auditLog.Record(
            nameof(Slot),
            productId.ToString(),
            "SlotsCreated",
            after: BatchSnapshot(created));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<CreateSlotsResponse>.Success(new CreateSlotsResponse(
            created.Count,
            created[0].StartsAt,
            created[^1].StartsAt));
    }

    /// <summary>Reads one slot.</summary>
    /// <param name="id">The slot id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The slot, or <see cref="SlotErrors.NotFound"/>.</returns>
    public async Task<Result<SlotResponse>> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var slot = await slots.GetAsync(id, cancellationToken).ConfigureAwait(false);

        return slot is null
            ? Result<SlotResponse>.Failure(SlotErrors.NotFound)
            : Result<SlotResponse>.Success(ToResponse(slot));
    }

    /// <summary>Reads a page of a product's slots in start order.</summary>
    /// <param name="productId">The owning product.</param>
    /// <param name="from">Earliest start to include, or null for no lower bound.</param>
    /// <param name="to">Latest start to include, exclusive, or null for no upper bound.</param>
    /// <param name="cursor">Opaque cursor from a previous page, or null to start.</param>
    /// <param name="limit">Requested page size; clamped to the allowed range.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A page of slots, or a cursor or not-found error.</returns>
    public async Task<Result<Page<SlotResponse>>> ListAsync(
        Guid productId,
        DateTimeOffset? from,
        DateTimeOffset? to,
        string? cursor,
        int? limit,
        CancellationToken cancellationToken)
    {
        if (await products.GetAsync(productId, cancellationToken).ConfigureAwait(false) is null)
        {
            return Result<Page<SlotResponse>>.Failure(ProductErrors.NotFound);
        }

        var after = Cursor.DecodeTimestamped(cursor);
        if (after.IsFailure)
        {
            return Result<Page<SlotResponse>>.Failure(after.Error);
        }

        var pageSize = PageLimits.Clamp(limit);

        var rows = await slots
            .ListAsync(productId, from, to, after.Value, pageSize + 1, cancellationToken)
            .ConfigureAwait(false);

        var hasMore = rows.Count > pageSize;
        var page = (hasMore ? rows.Take(pageSize) : rows).ToList();
        var items = page.Select(ToResponse).ToList();

        // Ordered by start, so the cursor carries the start as well as the id.
        var nextCursor = hasMore && page.Count > 0
            ? Cursor.Encode(page[^1].StartsAt, page[^1].Id)
            : null;

        return Result<Page<SlotResponse>>.Success(new Page<SlotResponse>(items, nextCursor));
    }

    /// <summary>Moves one slot and its sales window.</summary>
    /// <param name="id">The slot id.</param>
    /// <param name="request">The requested times.</param>
    /// <param name="expectedRowVersion">Row version from the caller's <c>If-Match</c> header.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated slot, or a validation, concurrency or not-found error.</returns>
    public async Task<Result<SlotResponse>> UpdateAsync(
        Guid id,
        UpdateSlotRequest request,
        byte[] expectedRowVersion,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(expectedRowVersion);

        var slot = await slots.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (slot is null)
        {
            return Result<SlotResponse>.Failure(SlotErrors.NotFound);
        }

        if (!slot.RowVersion.AsSpan().SequenceEqual(expectedRowVersion))
        {
            return Result<SlotResponse>.Failure(ConcurrencyErrors.ETagStale);
        }

        var before = Snapshot(slot);
        var (startedAt, endedAt) = (slot.StartsAt, slot.EndsAt);

        var reschedule = slot.Reschedule(
            request.StartsAt,
            request.EndsAt,
            request.SalesOpenAt,
            request.SalesCloseAt);

        if (reschedule.IsFailure)
        {
            return Result<SlotResponse>.Failure(reschedule.Error);
        }

        // Moving a slot changes when buyers must turn up, so it is a sensitive action.
        auditLog.Record(nameof(Slot), slot.Id.ToString(), "Rescheduled", before, Snapshot(slot));

        if (slot.StartsAt == startedAt && slot.EndsAt == endedAt)
        {
            // Only the sales window changed, which matters to nobody who already holds a ticket.
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            return Result<SlotResponse>.Success(ToResponse(slot));
        }

        outbox.Queue(
            slot.OrganizationId,
            WebhookEventTypes.SlotChanged,
            ChangedEvent(slot, startedAt, endedAt),
            EventAudience.SellersOf(slot.Id));

        // A ticket carries its own entry window, so sold ones have to move with the slot. Left
        // behind, they would be refused at the gate at the new time.
        await unitOfWork
            .SaveChangesAsync(
                token => tickets.MoveEntryWindowAsync(
                    slot.Id,
                    TicketIssuer.EntryOpensAt(slot.StartsAt),
                    slot.EndsAt,
                    timeProvider.GetUtcNow(),
                    token),
                cancellationToken)
            .ConfigureAwait(false);

        return Result<SlotResponse>.Success(ToResponse(slot));
    }

    /// <summary>
    /// Loads the owning product and its venue, refusing when the product is absent or archived.
    /// </summary>
    private async Task<Result<(Product Product, Venue Venue)>> LoadProductContextAsync(
        Guid productId,
        CancellationToken cancellationToken)
    {
        var product = await products.GetAsync(productId, cancellationToken).ConfigureAwait(false);
        if (product is null)
        {
            return Result<(Product, Venue)>.Failure(ProductErrors.NotFound);
        }

        if (product.Status == ProductStatus.Archived)
        {
            return Result<(Product, Venue)>.Failure(ProductErrors.ArchivedIsReadOnly);
        }

        var venue = await venues.GetAsync(product.VenueId, cancellationToken).ConfigureAwait(false);

        return venue is null
            ? Result<(Product, Venue)>.Failure(ProductErrors.VenueNotFound)
            : Result<(Product, Venue)>.Success((product, venue));
    }

    private static SlotResponse ToResponse(Slot slot) => new(
        slot.Id,
        slot.ProductId,
        slot.StartsAt,
        slot.EndsAt,
        slot.SalesOpenAt,
        slot.SalesCloseAt,
        slot.Status,
        ETag.Format(slot.RowVersion));

    private static string Snapshot(Slot slot) =>
        $$"""
        {"startsAt":"{{Iso(slot.StartsAt)}}","endsAt":"{{Iso(slot.EndsAt)}}","salesOpenAt":{{IsoOrNull(slot.SalesOpenAt)}},"salesCloseAt":"{{Iso(slot.SalesCloseAt)}}","status":"{{slot.Status}}"}
        """;

    private static string ChangedEvent(
        Slot slot,
        DateTimeOffset previousStartsAt,
        DateTimeOffset previousEndsAt) =>
        $$"""
        {"slotId":"{{slot.Id}}","productId":"{{slot.ProductId}}","organizationId":"{{slot.OrganizationId}}","startsAt":"{{Iso(slot.StartsAt)}}","endsAt":"{{Iso(slot.EndsAt)}}","previousStartsAt":"{{Iso(previousStartsAt)}}","previousEndsAt":"{{Iso(previousEndsAt)}}"}
        """;

    private static string BatchSnapshot(List<Slot> created) =>
        $$"""
        {"created":{{created.Count}},"firstStartsAt":"{{Iso(created[0].StartsAt)}}","lastStartsAt":"{{Iso(created[^1].StartsAt)}}"}
        """;

    private static string Iso(DateTimeOffset value) =>
        value.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture);

    private static string IsoOrNull(DateTimeOffset? value) =>
        value is { } present ? $"\"{Iso(present)}\"" : "null";
}
