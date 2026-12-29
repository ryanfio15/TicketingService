using Ticketing.Domain.Common;

namespace Ticketing.Domain.Reporting;

/// <summary>
/// One day's sales for one product, slot, channel and ticket type (spec section 12.7).
/// </summary>
/// <remarks>
/// Reports read these rows rather than the transactional tables, so a report never competes with
/// checkout for the same pages.
///
/// The rows are <em>recomputed</em> from source for a day rather than incremented as events
/// arrive, and that is a deliberate departure from the letter of spec section 12.7. Incrementing
/// is faster and permanently wrong the first time an event is missed or applied twice: the drift
/// is silent, compounds, and the only way to find it is the nightly rebuild the spec already
/// requires. Keeping one path rather than two removes the class of bug where the increment and
/// the rebuild disagree, and makes every pass idempotent. The cost is that a rollup is as fresh
/// as the last pass rather than as fresh as the last order, which for a finance report is the
/// right trade.
///
/// The day is a <em>venue-local</em> date, not a UTC one. A sales day is what the venue would
/// call a day: an 11pm sale in New York belongs to that evening's trading, not to the following
/// morning's because UTC had already rolled over. Every stored instant stays UTC (CLAUDE.md); only
/// the bucketing is local.
/// </remarks>
public sealed class SalesRollup : Entity
{
    private SalesRollup(
        Guid id,
        Guid organizationId,
        DateOnly day,
        Guid productId,
        Guid slotId,
        Guid? channelId,
        Guid ticketTypeId) : base(id)
    {
        OrganizationId = organizationId;
        Day = day;
        ProductId = productId;
        SlotId = slotId;
        ChannelId = channelId;
        TicketTypeId = ticketTypeId;
    }

    private SalesRollup()
    {
    }

    /// <summary>Owning tenant.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>The venue-local date this activity belongs to.</summary>
    public DateOnly Day { get; private set; }

    /// <summary>The product sold.</summary>
    public Guid ProductId { get; private set; }

    /// <summary>The occurrence sold.</summary>
    public Guid SlotId { get; private set; }

    /// <summary>The channel it was sold through, or null for an unchannelled sale.</summary>
    public Guid? ChannelId { get; private set; }

    /// <summary>The admission category sold.</summary>
    public Guid TicketTypeId { get; private set; }

    /// <summary>Admissions sold.</summary>
    public int Units { get; private set; }

    /// <summary>Gross value at list price, before discounts.</summary>
    public decimal Gross { get; private set; }

    /// <summary>Discounts applied.</summary>
    public decimal Discounts { get; private set; }

    /// <summary>Fees charged.</summary>
    public decimal Fees { get; private set; }

    /// <summary>Tax charged.</summary>
    public decimal Tax { get; private set; }

    /// <summary>What the buyer was actually charged.</summary>
    public decimal Net { get; private set; }

    /// <summary>Money returned against these lines.</summary>
    public decimal Refunded { get; private set; }

    /// <summary>Admissions withdrawn without money moving.</summary>
    public int VoidedUnits { get; private set; }

    /// <summary>The currency every amount here is in.</summary>
    public string Currency { get; private set; } = string.Empty;

    /// <summary>When this row was last recomputed.</summary>
    public DateTimeOffset ComputedAt { get; private set; }

    /// <summary>Builds a rollup row from a computed total.</summary>
    /// <param name="organizationId">Owning tenant.</param>
    /// <param name="day">The venue-local date.</param>
    /// <param name="productId">The product.</param>
    /// <param name="slotId">The slot.</param>
    /// <param name="channelId">The channel, or null.</param>
    /// <param name="ticketTypeId">The ticket type.</param>
    /// <param name="totals">The figures for this bucket.</param>
    /// <param name="computedAt">When the pass ran.</param>
    /// <returns>The row, or a validation error.</returns>
    public static Result<SalesRollup> From(
        Guid organizationId,
        DateOnly day,
        Guid productId,
        Guid slotId,
        Guid? channelId,
        Guid ticketTypeId,
        SalesTotals totals,
        DateTimeOffset computedAt)
    {
        ArgumentNullException.ThrowIfNull(totals);

        if (organizationId == Guid.Empty || slotId == Guid.Empty || ticketTypeId == Guid.Empty)
        {
            return Result<SalesRollup>.Failure(ReportingErrors.RollupIncomplete);
        }

        var rollup = new SalesRollup(
            NewId(),
            organizationId,
            day,
            productId,
            slotId,
            channelId,
            ticketTypeId)
        {
            Units = totals.Units,
            Gross = totals.Gross,
            Discounts = totals.Discounts,
            Fees = totals.Fees,
            Tax = totals.Tax,
            Net = totals.Net,
            Refunded = totals.Refunded,
            VoidedUnits = totals.VoidedUnits,
            Currency = totals.Currency,
            ComputedAt = computedAt,
        };

        return Result<SalesRollup>.Success(rollup);
    }
}

/// <summary>The figures one rollup bucket holds.</summary>
/// <param name="Units">Admissions sold.</param>
/// <param name="Gross">Gross value before discounts.</param>
/// <param name="Discounts">Discounts applied.</param>
/// <param name="Fees">Fees charged.</param>
/// <param name="Tax">Tax charged.</param>
/// <param name="Net">What the buyer was charged.</param>
/// <param name="Refunded">Money returned.</param>
/// <param name="VoidedUnits">Admissions withdrawn without money moving.</param>
/// <param name="Currency">The currency of every amount.</param>
public sealed record SalesTotals(
    int Units,
    decimal Gross,
    decimal Discounts,
    decimal Fees,
    decimal Tax,
    decimal Net,
    decimal Refunded,
    int VoidedUnits,
    string Currency);

/// <summary>Error codes raised by reporting.</summary>
public static class ReportingErrors
{
    /// <summary>A rollup row was missing something it cannot be built without.</summary>
    public static readonly Error RollupIncomplete = new(
        "REPORT_ROLLUP_INCOMPLETE",
        "A sales rollup needs a tenant, a slot and a ticket type.");

    /// <summary>The requested range was backwards or longer than reporting allows.</summary>
    public static readonly Error RangeInvalid = new(
        "REPORT_RANGE_INVALID",
        "A report range must start on or before it ends and cover at most 366 days.");

    /// <summary>The first copy to the reporting database is not complete (ADR 0021).</summary>
    public static readonly Error NotReady = new(
        "REPORTING_NOT_READY",
        "Lists and reports are being prepared. Try again in a few minutes.");

    /// <summary>The report asked for a venue that does not exist in this organization.</summary>
    public static readonly Error VenueNotFound = new(
        "REPORT_VENUE_NOT_FOUND",
        "No venue with that id exists in this organization.");
}
