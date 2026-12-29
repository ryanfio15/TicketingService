using Ticketing.Application.Common;
using Ticketing.Domain.Channels;
using Ticketing.Domain.Orders;

namespace Ticketing.Application.Reporting;

/// <summary>How a sales report is grouped (spec section 12.7).</summary>
public enum SalesGrouping
{
    /// <summary>One row per venue-local day.</summary>
    Day = 1,

    /// <summary>One row per product.</summary>
    Product = 2,

    /// <summary>One row per slot.</summary>
    Slot = 3,

    /// <summary>One row per channel.</summary>
    Channel = 4,

    /// <summary>One row per ticket type.</summary>
    TicketType = 5,
}

/// <summary>What a sales report should cover.</summary>
/// <param name="From">First venue-local day, inclusive.</param>
/// <param name="To">Last venue-local day, inclusive.</param>
/// <param name="GroupBy">How to group the rows.</param>
/// <param name="ProductId">Only this product, or null for all.</param>
/// <param name="ChannelId">Only this channel, or null for all.</param>
/// <param name="VenueId">Only this venue, or null for all.</param>
public sealed record SalesReportQuery(
    DateOnly From,
    DateOnly To,
    SalesGrouping GroupBy,
    Guid? ProductId,
    Guid? ChannelId,
    Guid? VenueId = null);

/// <summary>A paid order whose tax needs checking, because the tax service was down (ADR 0005).</summary>
/// <param name="OrderId">The order.</param>
/// <param name="ConfirmedAt">When it was paid, in UTC.</param>
/// <param name="Status">Where it is now.</param>
/// <param name="Total">What the buyer was charged, tax included.</param>
/// <param name="TaxCharged">
/// The tax in that total, at the fallback rate. Excludes any charged on a later exchange.
/// </param>
/// <param name="Refunded">Money returned since.</param>
/// <param name="Currency">The currency of every amount.</param>
public sealed record TaxReviewRow(
    Guid OrderId,
    DateTimeOffset ConfirmedAt,
    OrderStatus Status,
    decimal Total,
    decimal TaxCharged,
    decimal Refunded,
    string Currency);

/// <summary>One grouped row of the sales report.</summary>
/// <param name="Key">What this row is grouped by, as a readable value.</param>
/// <param name="Day">The day, when grouped by day; otherwise null.</param>
/// <param name="ProductId">The product, when the grouping implies one.</param>
/// <param name="SlotId">The slot, when the grouping implies one.</param>
/// <param name="ChannelId">The channel, when the grouping implies one.</param>
/// <param name="TicketTypeId">The ticket type, when the grouping implies one.</param>
/// <param name="Units">Admissions sold.</param>
/// <param name="Gross">Gross value before discounts.</param>
/// <param name="Discounts">Discounts applied.</param>
/// <param name="Fees">Fees charged.</param>
/// <param name="Tax">Tax charged.</param>
/// <param name="Net">What buyers were charged.</param>
/// <param name="Refunded">Money returned.</param>
/// <param name="VoidedUnits">Admissions withdrawn without money moving.</param>
/// <param name="Currency">The currency of every amount.</param>
public sealed record SalesReportRow(
    string Key,
    DateOnly? Day,
    Guid? ProductId,
    Guid? SlotId,
    Guid? ChannelId,
    Guid? TicketTypeId,
    int Units,
    decimal Gross,
    decimal Discounts,
    decimal Fees,
    decimal Tax,
    decimal Net,
    decimal Refunded,
    int VoidedUnits,
    string Currency);

/// <summary>A sales report's rows, with the staleness of the rollups behind them.</summary>
/// <param name="Rows">One row per group.</param>
/// <param name="ComputedAt">
/// The <em>oldest</em> rollup timestamp among the rows, or null when the range held none. The
/// oldest rather than the newest: a report is only as current as its least current row, and
/// reporting the newest would describe a freshness the figures do not have.
/// </param>
public sealed record SalesReportData(
    IReadOnlyList<SalesReportRow> Rows,
    DateTimeOffset? ComputedAt);

/// <summary>One refund or void (spec section 12.7).</summary>
/// <param name="Kind">Either <c>Refund</c> or <c>Void</c>.</param>
/// <param name="OccurredAt">When it happened, in UTC.</param>
/// <param name="OrderId">The order it was against.</param>
/// <param name="Amount">Money returned. Zero for a void, which moves none.</param>
/// <param name="Fee">What the organization kept.</param>
/// <param name="Currency">The currency.</param>
/// <param name="Units">Admissions affected.</param>
/// <param name="Reason">Why, as recorded by whoever did it.</param>
/// <param name="Actor">Who did it.</param>
public sealed record RefundReportRow(
    string Kind,
    DateTimeOffset OccurredAt,
    Guid OrderId,
    decimal Amount,
    decimal Fee,
    string Currency,
    int Units,
    string? Reason,
    string? Actor);

/// <summary>Scanned versus sold for one slot (spec section 12.7).</summary>
/// <param name="SlotId">The occurrence.</param>
/// <param name="StartsAt">When it starts, in UTC.</param>
/// <param name="Sold">Admissions issued and still valid.</param>
/// <param name="Admitted">Admissions scanned in.</param>
/// <param name="NoShows">Issued but never scanned.</param>
/// <param name="RejectedScans">Scans refused, for any reason.</param>
/// <param name="DuplicateScans">
/// Scans refused because the admission had already been used, including the offline duplicates
/// spec section 10 flags.
/// </param>
public sealed record RedemptionReportRow(
    Guid SlotId,
    DateTimeOffset StartsAt,
    int Sold,
    int Admitted,
    int NoShows,
    int RejectedScans,
    int DuplicateScans);

/// <summary>Capacity and use for one inventory pool (spec section 12.7).</summary>
/// <param name="SlotId">The occurrence.</param>
/// <param name="StartsAt">When it starts, in UTC.</param>
/// <param name="ChannelId">The channel this pool is allotted to, or null for the shared pool.</param>
/// <param name="Capacity">Units in the pool.</param>
/// <param name="Held">Units currently held.</param>
/// <param name="Sold">Units sold.</param>
/// <param name="LiveTickets">
/// Admissions that actually exist for this slot. The inventory check in spec section 12.7
/// compares this with <paramref name="Sold"/>, and any difference is a bug.
/// </param>
public sealed record InventoryUtilizationRow(
    Guid SlotId,
    DateTimeOffset StartsAt,
    Guid? ChannelId,
    int Capacity,
    int Held,
    int Sold,
    int LiveTickets);

/// <summary>What one partner sold and what that means commercially (spec section 12.7).</summary>
/// <param name="PartnerId">The partner.</param>
/// <param name="LegalName">The name on the contract.</param>
/// <param name="PaymentMode">Who collected the buyer's money.</param>
/// <param name="RatePercent">Commission under <c>Collected</c>, net rate under <c>OnAccount</c>.</param>
/// <param name="Units">Admissions sold in the period.</param>
/// <param name="GrossSales">What buyers were charged.</param>
/// <param name="Refunds">Money returned.</param>
/// <param name="NetSales">Charged less returned.</param>
/// <param name="AmountOwedToOrganization">
/// What the partner owes, under <c>OnAccount</c>: they took the money and keep their margin.
/// Zero for a <c>Collected</c> partner.
/// </param>
/// <param name="CommissionDueToPartner">
/// What the organization owes the partner, under <c>Collected</c>. Zero for <c>OnAccount</c>.
/// </param>
/// <param name="Currency">The currency of every amount.</param>
public sealed record PartnerStatementRow(
    Guid PartnerId,
    string LegalName,
    ChannelPaymentMode PaymentMode,
    decimal RatePercent,
    int Units,
    decimal GrossSales,
    decimal Refunds,
    decimal NetSales,
    decimal AmountOwedToOrganization,
    decimal CommissionDueToPartner,
    string Currency);

/// <summary>A report and the range it covers.</summary>
/// <typeparam name="TRow">The row type.</typeparam>
/// <param name="From">First venue-local day, inclusive.</param>
/// <param name="To">Last venue-local day, inclusive.</param>
/// <param name="Rows">The rows.</param>
/// <param name="ComputedAt">
/// How current the figures are: everything older is in them. For sales, the last rollup pass. For the
/// others, the last copy to the reporting database, or null when they are read from the source.
/// </param>
/// <remarks>
/// <paramref name="ComputedAt"/> is on the response on purpose. A sales report is as fresh as the
/// last rollup pass, not as fresh as the last order, and somebody reconciling at the end of a
/// trading day needs to know which — otherwise a figure that is merely stale looks like a figure
/// that is wrong.
/// </remarks>
public sealed record ReportResponse<TRow>(
    DateOnly From,
    DateOnly To,
    IReadOnlyList<TRow> Rows,
    DateTimeOffset? ComputedAt);

/// <summary>Limits on what a single report may ask for.</summary>
public static class ReportLimits
{
    /// <summary>Longest range a single report may cover, in days.</summary>
    /// <remarks>
    /// A year and a day, so a full calendar year inclusive of both ends fits. Anything longer is
    /// an export rather than a report, and would hold a connection open long enough to matter.
    /// </remarks>
    public const int MaxRangeDays = 366;
}
