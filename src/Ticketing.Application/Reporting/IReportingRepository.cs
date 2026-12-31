using Ticketing.Contracts;
namespace Ticketing.Application.Reporting;

/// <summary>
/// Reporting reads and the rollup recompute (spec section 12.7).
/// </summary>
/// <remarks>
/// Hand-written SQL rather than EF Core, because every method here is an aggregation over the
/// largest tables in the schema and the shape of the query is the thing being reviewed
/// (CLAUDE.md routes hot paths to Dapper for the same reason).
///
/// The recompute methods take the organization explicitly: the caller is a worker job with no
/// ambient tenant (ADR 0007).
/// </remarks>
public interface IReportingRepository
{
    /// <summary>Whether a venue belongs to the organization.</summary>
    /// <param name="organizationId">The tenant.</param>
    /// <param name="venueId">The venue.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when it does.</returns>
    Task<bool> VenueExistsAsync(
        Guid organizationId,
        Guid venueId,
        CancellationToken cancellationToken);

    /// <summary>Paid orders whose tax came from a fallback rate, oldest first (ADR 0005).</summary>
    /// <param name="organizationId">The tenant.</param>
    /// <param name="after">The last row already read, or null to start.</param>
    /// <param name="limit">Maximum rows to return.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>One row per order.</returns>
    Task<IReadOnlyList<TaxReviewRow>> ReadTaxReviewAsync(
        Guid organizationId,
        (DateTimeOffset ConfirmedAt, Guid OrderId)? after,
        int limit,
        CancellationToken cancellationToken);

    /// <summary>Organizations with activity that a rollup pass should look at.</summary>
    /// <param name="since">Only organizations with orders confirmed after this instant.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Organization ids.</returns>
    Task<IReadOnlyList<Guid>> ListOrganizationsWithActivityAsync(
        DateTimeOffset since,
        CancellationToken cancellationToken);

    /// <summary>
    /// Recomputes one organization's sales rollups for a span of venue-local days.
    /// </summary>
    /// <param name="organizationId">The tenant.</param>
    /// <param name="fromDay">First local day to rebuild, inclusive.</param>
    /// <param name="toDay">Last local day to rebuild, inclusive.</param>
    /// <param name="computedAt">When the pass ran.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>How many rollup rows the span now holds.</returns>
    /// <remarks>
    /// Deletes and rewrites the span in one transaction, which is what makes a pass idempotent
    /// and self-healing: running it twice leaves the same rows, and a day that was wrong becomes
    /// right without anybody reconciling counters. Replacing a span rather than merging it also
    /// means an order that was refunded away stops being counted, which an incremental update
    /// would have to remember to subtract.
    ///
    /// An organization that has no rollups yet gets all its days, whatever the span.
    /// </remarks>
    Task<int> RebuildSalesRollupsAsync(
        Guid organizationId,
        DateOnly fromDay,
        DateOnly toDay,
        DateTimeOffset computedAt,
        CancellationToken cancellationToken);

    /// <summary>Reads the sales report for a range.</summary>
    /// <param name="organizationId">The tenant.</param>
    /// <param name="query">What to include and how to group it.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The grouped rows, and when the rollups behind them were last rebuilt.</returns>
    Task<SalesReportData> ReadSalesAsync(
        Guid organizationId,
        SalesReportQuery query,
        CancellationToken cancellationToken);

    /// <summary>Reads refunds and voids for a range.</summary>
    /// <param name="organizationId">The tenant.</param>
    /// <param name="from">First local day, inclusive.</param>
    /// <param name="to">Last local day, inclusive.</param>
    /// <param name="venueId">One venue, or null for all.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>One row per refund or void.</returns>
    /// <remarks>
    /// Read row by row rather than from a rollup, deliberately. Spec section 12.7 wants the reason and
    /// the actor on every row, which are per-event facts a daily total cannot carry, and the
    /// volume is a rounding error next to sales: an organization that refunds as often as it
    /// sells has a bigger problem than a slow report.
    /// </remarks>
    Task<IReadOnlyList<RefundReportRow>> ReadRefundsAsync(
        Guid organizationId,
        DateOnly from,
        DateOnly to,
        Guid? venueId,
        CancellationToken cancellationToken);

    /// <summary>Reads redemption activity for a range.</summary>
    /// <param name="organizationId">The tenant.</param>
    /// <param name="from">First local day, inclusive.</param>
    /// <param name="to">Last local day, inclusive.</param>
    /// <param name="venueId">One venue, or null for all.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>One row per slot.</returns>
    Task<IReadOnlyList<RedemptionReportRow>> ReadRedemptionsAsync(
        Guid organizationId,
        DateOnly from,
        DateOnly to,
        Guid? venueId,
        CancellationToken cancellationToken);

    /// <summary>Reads capacity and allotment use per slot.</summary>
    /// <param name="organizationId">The tenant.</param>
    /// <param name="from">First local day, inclusive.</param>
    /// <param name="to">Last local day, inclusive.</param>
    /// <param name="venueId">One venue, or null for all.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>One row per pool.</returns>
    Task<IReadOnlyList<InventoryUtilizationRow>> ReadInventoryUtilizationAsync(
        Guid organizationId,
        DateOnly from,
        DateOnly to,
        Guid? venueId,
        CancellationToken cancellationToken);

    /// <summary>Reads what each partner sold, owes, or is owed, for a period.</summary>
    /// <param name="organizationId">The tenant.</param>
    /// <param name="from">First local day, inclusive.</param>
    /// <param name="to">Last local day, inclusive.</param>
    /// <param name="partnerId">One partner, or null for all.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>One row per partner.</returns>
    Task<IReadOnlyList<PartnerStatementRow>> ReadPartnerStatementsAsync(
        Guid organizationId,
        DateOnly from,
        DateOnly to,
        Guid? partnerId,
        CancellationToken cancellationToken);
}
