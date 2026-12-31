using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Ticketing.Api.Authentication;
using Ticketing.Api.RateLimiting;
using Ticketing.Api.Sharding;
using Ticketing.Application.Common;
using Ticketing.Application.Reconciliation;
using Ticketing.Application.Reporting;
using Ticketing.Contracts;

namespace Ticketing.Api.Controllers;

/// <summary>
/// Sales, refunds, redemptions and reconciliation reports (spec section 12.7).
/// </summary>
/// <remarks>
/// Finance and OrgAdmin. Reports aggregate what the organization took and what it owes, which is
/// the authority spec section 5 gives Finance; a ProductManager who can edit the catalogue has no
/// business reading the takings.
///
/// Every range is in the venue's own time zone, as spec section 12.7 requires, while every
/// timestamp in a response stays UTC. Ranges are capped at a year: anything longer is an export
/// rather than a report.
///
/// Where events are spread over several databases, reports are a few seconds behind, and
/// <c>computedAt</c> says from when they are.
/// </remarks>
/// <param name="reports">Reporting use cases.</param>
/// <param name="reconciliation">Reconciliation findings.</param>
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/reports")]
[DataOn(DataSource.Reporting)]
[Authorize(Roles = $"{Roles.OrgAdmin},{Roles.Finance}")]
[EnableRateLimiting(RateLimitPolicies.Reports)]
public sealed class ReportsController(
    ReportService reports,
    ReconciliationReadService reconciliation) : TicketingControllerBase
{
    /// <summary>Units, money and refunds over a range.</summary>
    /// <param name="from">First venue-local day, inclusive.</param>
    /// <param name="to">Last venue-local day, inclusive.</param>
    /// <param name="groupBy">How to group the rows. Defaults to by day.</param>
    /// <param name="productId">Only this product, or omit for all.</param>
    /// <param name="channelId">Only this channel, or omit for all.</param>
    /// <param name="venueId">Only this venue, or omit for all.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The report.</returns>
    /// <remarks>
    /// Read from daily rollups rather than the order tables, so a report never competes with
    /// checkout. <c>computedAt</c> on the response says when those rollups were last rebuilt: a
    /// sales figure is as fresh as the last rollup pass, not as fresh as the last order, and
    /// anybody reconciling a trading day needs to know which.
    /// </remarks>
    /// <response code="200">The report.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the Finance or OrgAdmin role.</response>
    /// <response code="404">No such venue in the caller's organization.</response>
    /// <response code="422">The range was backwards or longer than a year.</response>
    /// <response code="503">Reports are being prepared after an installation change. Try again later.</response>
    [HttpGet("sales")]
    [ProducesResponseType(typeof(ReportResponse<SalesReportRow>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<ReportResponse<SalesReportRow>>> Sales(
        [FromQuery] DateOnly from,
        [FromQuery] DateOnly to,
        [FromQuery] SalesGrouping groupBy,
        [FromQuery] Guid? productId,
        [FromQuery] Guid? channelId,
        [FromQuery] Guid? venueId,
        CancellationToken cancellationToken)
    {
        var result = await reports
            .SalesAsync(
                new SalesReportQuery(
                    from,
                    to,
                    groupBy == default ? SalesGrouping.Day : groupBy,
                    productId,
                    channelId,
                    venueId),
                cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }

    /// <summary>Refunds and voids, with the reason and actor on each row.</summary>
    /// <param name="from">First venue-local day, inclusive.</param>
    /// <param name="to">Last venue-local day, inclusive.</param>
    /// <param name="venueId">Only this venue, or omit for all.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The report.</returns>
    /// <remarks>
    /// Refunds and voids appear in one list because to a finance reader they are the same
    /// question — what did we give back, and who decided — differing only in whether money moved.
    /// Read row by row rather than from a rollup: the reason and the actor are per-event facts a
    /// daily total cannot carry.
    /// </remarks>
    /// <response code="200">The report.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the Finance or OrgAdmin role.</response>
    /// <response code="404">No such venue in the caller's organization.</response>
    /// <response code="422">The range was backwards or longer than a year.</response>
    /// <response code="503">Reports are being prepared after an installation change. Try again later.</response>
    [HttpGet("refunds")]
    [ProducesResponseType(typeof(ReportResponse<RefundReportRow>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<ReportResponse<RefundReportRow>>> Refunds(
        [FromQuery] DateOnly from,
        [FromQuery] DateOnly to,
        [FromQuery] Guid? venueId,
        CancellationToken cancellationToken)
    {
        var result = await reports.RefundsAsync(from, to, venueId, cancellationToken).ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }

    /// <summary>Scanned versus sold, with no-shows and duplicate scans.</summary>
    /// <param name="from">First venue-local day, inclusive.</param>
    /// <param name="to">Last venue-local day, inclusive.</param>
    /// <param name="venueId">Only this venue, or omit for all.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The report.</returns>
    /// <remarks>
    /// Bucketed by the slot's own local date rather than the scan's, because a gate report is
    /// read against the performance it belongs to: a scan at ten past midnight for a show that
    /// started at half past eleven belongs to that show.
    /// </remarks>
    /// <response code="200">The report.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the Finance or OrgAdmin role.</response>
    /// <response code="404">No such venue in the caller's organization.</response>
    /// <response code="422">The range was backwards or longer than a year.</response>
    /// <response code="503">Reports are being prepared after an installation change. Try again later.</response>
    [HttpGet("redemptions")]
    [ProducesResponseType(typeof(ReportResponse<RedemptionReportRow>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<ReportResponse<RedemptionReportRow>>> Redemptions(
        [FromQuery] DateOnly from,
        [FromQuery] DateOnly to,
        [FromQuery] Guid? venueId,
        CancellationToken cancellationToken)
    {
        var result = await reports
            .RedemptionsAsync(from, to, venueId, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }

    /// <summary>Capacity, holds and sales per pool, with the inventory drift check.</summary>
    /// <param name="from">First venue-local day, inclusive.</param>
    /// <param name="to">Last venue-local day, inclusive.</param>
    /// <param name="venueId">Only this venue, or omit for all.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The report.</returns>
    /// <remarks>
    /// <c>liveTickets</c> against <c>sold</c> is the check spec section 12.7 calls for: a pool's
    /// sold counter must equal the admissions that actually exist for it, and any difference
    /// means a bug. The figures are shown rather than asserted, so an operator can see the size
    /// and shape of a discrepancy instead of reading an alert that only says there is one.
    ///
    /// With several databases, a difference of a few can appear for some seconds while an event sells.
    /// </remarks>
    /// <response code="200">The report.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the Finance or OrgAdmin role.</response>
    /// <response code="404">No such venue in the caller's organization.</response>
    /// <response code="422">The range was backwards or longer than a year.</response>
    /// <response code="503">Reports are being prepared after an installation change. Try again later.</response>
    [HttpGet("inventory-utilization")]
    [ProducesResponseType(typeof(ReportResponse<InventoryUtilizationRow>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<ReportResponse<InventoryUtilizationRow>>> InventoryUtilization(
        [FromQuery] DateOnly from,
        [FromQuery] DateOnly to,
        [FromQuery] Guid? venueId,
        CancellationToken cancellationToken)
    {
        var result = await reports
            .InventoryUtilizationAsync(from, to, venueId, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }

    /// <summary>What each partner sold, and what is owed in which direction.</summary>
    /// <param name="from">First venue-local day, inclusive.</param>
    /// <param name="to">Last venue-local day, inclusive.</param>
    /// <param name="partnerId">One partner, or omit for all.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The report.</returns>
    /// <remarks>
    /// Which direction the money flows follows the partner's payment mode. Under
    /// <c>OnAccount</c> the partner collected the buyer's money and owes face value less their
    /// net rate; under <c>Collected</c> the organization took it and owes them commission. That
    /// is why the mode is fixed once statements exist — changing it would restate every period
    /// already settled.
    /// </remarks>
    /// <response code="200">The report.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the Finance or OrgAdmin role.</response>
    /// <response code="422">The range was backwards or longer than a year.</response>
    /// <response code="503">Reports are being prepared after an installation change. Try again later.</response>
    [HttpGet("partner-statements")]
    [ProducesResponseType(typeof(ReportResponse<PartnerStatementRow>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<ReportResponse<PartnerStatementRow>>> PartnerStatements(
        [FromQuery] DateOnly from,
        [FromQuery] DateOnly to,
        [FromQuery] Guid? partnerId,
        CancellationToken cancellationToken)
    {
        var result = await reports
            .PartnerStatementsAsync(from, to, partnerId, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }

    /// <summary>Paid orders whose tax needs checking, oldest first.</summary>
    /// <param name="cursor">Opaque cursor from a previous page's <c>nextCursor</c>.</param>
    /// <param name="limit">Page size, 1 to 200. Defaults to 50.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A page of orders.</returns>
    /// <remarks>
    /// When the tax service is unreachable, checkout charges the configured fallback rate and flags
    /// the order. Its tickets are issued as normal. <c>taxCharged</c> is what was charged at that
    /// rate, to compare with what was really due.
    /// </remarks>
    /// <response code="200">A page of orders.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the Finance or OrgAdmin role.</response>
    /// <response code="422">The cursor was invalid.</response>
    /// <response code="503">Reports are being prepared after an installation change. Try again later.</response>
    [HttpGet("tax-review")]
    [ProducesResponseType(typeof(Page<TaxReviewRow>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<Page<TaxReviewRow>>> TaxReview(
        [FromQuery] string? cursor,
        [FromQuery] int? limit,
        CancellationToken cancellationToken)
    {
        var result = await reports
            .TaxReviewAsync(cursor, limit, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }

    /// <summary>The discrepancies the daily reconciliation found.</summary>
    /// <param name="openOnly">Exclude resolved findings. Defaults to true.</param>
    /// <param name="limit">Page size, 1 to 200. Defaults to 50.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The findings, most recently seen first.</returns>
    /// <remarks>
    /// Spec section 12.7's three checks list their exceptions here: payments this system records
    /// that the provider does not (or the reverse, or for a different amount), inventory pools
    /// whose sold counter disagrees with the admissions that exist, and refunds committed here
    /// that never reached the provider.
    ///
    /// <c>occurrenceCount</c> is the number worth watching. A finding that climbs day after day
    /// is one nobody is dealing with, which a single timestamp would not show. A finding with a
    /// <c>resolvedBy</c> was closed by a person; one with only a <c>resolvedAt</c> stopped being
    /// found, which is not the same thing.
    /// </remarks>
    /// <response code="200">The findings.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the Finance or OrgAdmin role.</response>
    /// <response code="503">Reports are being prepared after an installation change. Try again later.</response>
    [HttpGet("reconciliation")]
    [ProducesResponseType(
        typeof(IReadOnlyList<ReconciliationFindingResponse>),
        StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<IReadOnlyList<ReconciliationFindingResponse>>> Reconciliation(
        [FromQuery] bool openOnly = true,
        [FromQuery] int? limit = null,
        CancellationToken cancellationToken = default)
    {
        var result = await reconciliation
            .ListAsync(openOnly, limit, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }

    /// <summary>Closes a reconciliation finding.</summary>
    /// <param name="id">The finding.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The closed finding.</returns>
    /// <remarks>
    /// A record of a decision, not a fix. If the discrepancy is still there the next pass reopens
    /// it, which is deliberate: the case worth protecting against is somebody looking at a real
    /// problem, concluding it was fine, and being wrong. The action is audited, because closing a
    /// money discrepancy by hand needs an owner.
    /// </remarks>
    /// <response code="200">The finding is closed.</response>
    /// <response code="401">No token was supplied, or it failed validation.</response>
    /// <response code="403">The caller lacks the Finance or OrgAdmin role.</response>
    /// <response code="404">No such finding in the caller's organization.</response>
    [HttpPost("reconciliation/{id:guid}/resolve")]
    [DataOn(DataSource.Service)]
    [ProducesResponseType(typeof(ReconciliationFindingResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ReconciliationFindingResponse>> ResolveFinding(
        Guid id,
        CancellationToken cancellationToken)
    {
        var result = await reconciliation
            .ResolveAsync(id, cancellationToken)
            .ConfigureAwait(false);

        return result.IsFailure ? Problem(result.Error) : Ok(result.Value);
    }
}
