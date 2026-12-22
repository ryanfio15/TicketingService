using Ticketing.Domain.Common;

namespace Ticketing.Domain.Catalog;

/// <summary>Lifecycle of a <see cref="Slot"/>.</summary>
public enum SlotStatus
{
    /// <summary>Due to happen. Sellable while the product is published and the window is open.</summary>
    Scheduled = 1,

    /// <summary>Called off. Existing tickets are voided and refunded by the worker (section 11).</summary>
    Cancelled = 2,
}

/// <summary>
/// One dated occurrence of a product, e.g. the 19:30 showing on 3 March. Inventory hangs off the
/// slot, and orders draw from that (docs/design/phase1.md section 3).
/// </summary>
/// <remarks>
/// Every instant stored here is UTC. The venue's time zone is applied when a rule is expanded
/// into slots and when times are displayed, never to what is persisted (CLAUDE.md).
/// </remarks>
public sealed class Slot : AggregateRoot
{
    private Slot(
        Guid id,
        Guid organizationId,
        Guid productId,
        DateTimeOffset startsAt,
        DateTimeOffset endsAt,
        DateTimeOffset? salesOpenAt,
        DateTimeOffset salesCloseAt) : base(id)
    {
        OrganizationId = organizationId;
        ProductId = productId;
        StartsAt = startsAt;
        EndsAt = endsAt;
        SalesOpenAt = salesOpenAt;
        SalesCloseAt = salesCloseAt;
        Status = SlotStatus.Scheduled;
    }

    private Slot()
    {
    }

    /// <summary>Owning tenant. Enforced by an EF Core global query filter.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>The product this slot is an occurrence of.</summary>
    public Guid ProductId { get; private set; }

    /// <summary>When the occurrence starts, in UTC.</summary>
    public DateTimeOffset StartsAt { get; private set; }

    /// <summary>When the occurrence ends, in UTC.</summary>
    public DateTimeOffset EndsAt { get; private set; }

    /// <summary>When sales open, in UTC, or null when they are already open.</summary>
    public DateTimeOffset? SalesOpenAt { get; private set; }

    /// <summary>When sales close, in UTC.</summary>
    public DateTimeOffset SalesCloseAt { get; private set; }

    /// <summary>Current lifecycle state.</summary>
    public SlotStatus Status { get; private set; }

    /// <summary>Creates a scheduled slot.</summary>
    /// <param name="organizationId">Owning tenant. Must not be empty.</param>
    /// <param name="productId">Owning product. Must not be empty.</param>
    /// <param name="startsAt">When the occurrence starts.</param>
    /// <param name="endsAt">When it ends. Must be after <paramref name="startsAt"/>.</param>
    /// <param name="salesOpenAt">When sales open, or null for already open.</param>
    /// <param name="salesCloseAt">
    /// When sales close. Must be after <paramref name="salesOpenAt"/> and at or before
    /// <paramref name="endsAt"/>.
    /// </param>
    /// <returns>The slot, or a validation error.</returns>
    public static Result<Slot> Create(
        Guid organizationId,
        Guid productId,
        DateTimeOffset startsAt,
        DateTimeOffset endsAt,
        DateTimeOffset? salesOpenAt,
        DateTimeOffset salesCloseAt)
    {
        if (organizationId == Guid.Empty)
        {
            return Result<Slot>.Failure(SlotErrors.OrganizationRequired);
        }

        if (productId == Guid.Empty)
        {
            return Result<Slot>.Failure(SlotErrors.ProductRequired);
        }

        var times = ValidateTimes(startsAt, endsAt, salesOpenAt, salesCloseAt);
        if (times.IsFailure)
        {
            return Result<Slot>.Failure(times.Error);
        }

        return Result<Slot>.Success(new Slot(
            NewId(),
            organizationId,
            productId,
            startsAt.ToUniversalTime(),
            endsAt.ToUniversalTime(),
            salesOpenAt?.ToUniversalTime(),
            salesCloseAt.ToUniversalTime()));
    }

    /// <summary>Moves the occurrence and its sales window.</summary>
    /// <param name="startsAt">New start.</param>
    /// <param name="endsAt">New end.</param>
    /// <param name="salesOpenAt">New sales open time, or null for already open.</param>
    /// <param name="salesCloseAt">New sales close time.</param>
    /// <returns>Success, or a validation or state error.</returns>
    /// <remarks>
    /// A cancelled slot is not rescheduled: its tickets have been voided and its buyers told it
    /// is not happening. Create a new slot instead. Moving a slot that has sold tickets sends
    /// <c>slot.changed</c> to every channel that sold it, which arrives with the outbox in M4.
    /// </remarks>
    public Result Reschedule(
        DateTimeOffset startsAt,
        DateTimeOffset endsAt,
        DateTimeOffset? salesOpenAt,
        DateTimeOffset salesCloseAt)
    {
        if (Status == SlotStatus.Cancelled)
        {
            return Result.Failure(SlotErrors.CancelledIsReadOnly);
        }

        var times = ValidateTimes(startsAt, endsAt, salesOpenAt, salesCloseAt);
        if (times.IsFailure)
        {
            return times;
        }

        StartsAt = startsAt.ToUniversalTime();
        EndsAt = endsAt.ToUniversalTime();
        SalesOpenAt = salesOpenAt?.ToUniversalTime();
        SalesCloseAt = salesCloseAt.ToUniversalTime();

        return Result.Success();
    }

    /// <summary>Calls the occurrence off.</summary>
    /// <returns>Success. Idempotent.</returns>
    /// <remarks>
    /// Only records that the occurrence is not happening, which is what stops it selling. Voiding
    /// its tickets and refunding its orders is a <see cref="SlotCancellation"/> the worker then
    /// works through in batches; a slot carrying thousands of admissions cannot settle them all
    /// inside the request that called it off.
    /// </remarks>
    public Result Cancel()
    {
        Status = SlotStatus.Cancelled;

        return Result.Success();
    }

    /// <summary>Whether this slot may be sold at a given moment.</summary>
    /// <param name="asOf">The moment to judge against.</param>
    /// <returns>True when the slot is scheduled and inside its sales window.</returns>
    /// <remarks>
    /// Whether the product is published is the product's business, not the slot's, so it is not
    /// considered here.
    /// </remarks>
    public bool IsOnSale(DateTimeOffset asOf) =>
        Status == SlotStatus.Scheduled
        && (SalesOpenAt is null || asOf >= SalesOpenAt.Value)
        && asOf < SalesCloseAt;

    private static Result ValidateTimes(
        DateTimeOffset startsAt,
        DateTimeOffset endsAt,
        DateTimeOffset? salesOpenAt,
        DateTimeOffset salesCloseAt)
    {
        if (endsAt <= startsAt)
        {
            return Result.Failure(SlotErrors.TimesInvalid);
        }

        if (salesOpenAt is { } open && open >= salesCloseAt)
        {
            return Result.Failure(SlotErrors.SalesWindowInvalid);
        }

        // Selling after the occurrence has finished cannot be fulfilled.
        if (salesCloseAt > endsAt)
        {
            return Result.Failure(SlotErrors.SalesWindowInvalid);
        }

        return Result.Success();
    }
}

/// <summary>Error codes raised by <see cref="Slot"/> and <see cref="SlotRecurrence"/>.</summary>
public static class SlotErrors
{
    /// <summary>A cancellation was requested without its slot, tenant or counts.</summary>
    public static readonly Error CancellationIncomplete = new(
        "SLOT_CANCELLATION_INCOMPLETE",
        "A slot cancellation needs an organization, a slot and non-negative counts.");

    /// <summary>A cancellation was requested with no reason or requester.</summary>
    public static readonly Error CancellationReasonRequired = new(
        "SLOT_CANCELLATION_REASON_REQUIRED",
        "Cancelling a slot requires a reason and a requester.");

    /// <summary>The clean-up has already finished.</summary>
    public static readonly Error CancellationFinished = new(
        "SLOT_CANCELLATION_FINISHED",
        "This slot cancellation has already finished.");

    /// <summary>No cancellation is recorded for that slot.</summary>
    public static readonly Error CancellationNotFound = new(
        "SLOT_CANCELLATION_NOT_FOUND",
        "That slot has not been cancelled.");

    /// <summary>No owning organization was supplied.</summary>
    public static readonly Error OrganizationRequired = new(
        "SLOT_ORGANIZATION_REQUIRED",
        "A slot must belong to an organization.");

    /// <summary>No owning product was supplied.</summary>
    public static readonly Error ProductRequired = new(
        "SLOT_PRODUCT_REQUIRED",
        "A slot must belong to a product.");

    /// <summary>The end was not after the start.</summary>
    public static readonly Error TimesInvalid = new(
        "SLOT_TIMES_INVALID",
        "A slot must end after it starts.");

    /// <summary>The sales window was empty, inverted, or ran past the occurrence.</summary>
    public static readonly Error SalesWindowInvalid = new(
        "SLOT_SALES_WINDOW_INVALID",
        "Sales must open before they close, and must close no later than the slot ends.");

    /// <summary>A cancelled slot cannot be rescheduled.</summary>
    public static readonly Error CancelledIsReadOnly = new(
        "SLOT_CANCELLED",
        "A cancelled slot cannot be changed. Create a new slot instead.");

    /// <summary>No slot with that id exists on this product.</summary>
    public static readonly Error NotFound = new(
        "SLOT_NOT_FOUND",
        "No slot with that id exists.");

    /// <summary>The recurrence ended before it started.</summary>
    public static readonly Error RecurrenceDatesInvalid = new(
        "SLOT_RECURRENCE_DATES_INVALID",
        "The recurrence end date must not be before its start date.");

    /// <summary>The recurrence spanned more days than one rule may cover.</summary>
    public static readonly Error RecurrenceTooLong = new(
        "SLOT_RECURRENCE_TOO_LONG",
        "A recurrence may span at most 400 days. Split a longer run into several rules.");

    /// <summary>The daily time window was inverted.</summary>
    public static readonly Error RecurrenceTimesInvalid = new(
        "SLOT_RECURRENCE_TIMES_INVALID",
        "The last start time must not be before the first start time.");

    /// <summary>The interval was negative, or zero across a window of times.</summary>
    public static readonly Error RecurrenceIntervalInvalid = new(
        "SLOT_RECURRENCE_INTERVAL_INVALID",
        "Interval must be positive, or zero only when the first and last start times are the same.");

    /// <summary>The slot duration was zero, negative, or longer than a day.</summary>
    public static readonly Error DurationInvalid = new(
        "SLOT_DURATION_INVALID",
        "Slot duration must be between 1 minute and 24 hours.");

    /// <summary>The rule matched no date, so it would have created nothing.</summary>
    public static readonly Error RecurrenceMatchesNothing = new(
        "SLOT_RECURRENCE_MATCHES_NOTHING",
        "The recurrence matches no dates, so it would create no slots.");

    /// <summary>The rule would generate more slots than one request may create.</summary>
    public static readonly Error BatchTooLarge = new(
        "SLOT_BATCH_TOO_LARGE",
        "A recurrence may create at most 2000 slots per request. Split the run into several requests.");

    /// <summary>A generated slot clashed with one that already exists.</summary>
    public static readonly Error AlreadyExists = new(
        "SLOT_ALREADY_EXISTS",
        "A slot for this product already starts at that time.");
}
