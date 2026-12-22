using Ticketing.Application.Abstractions;
using Ticketing.Domain.Common;
using Ticketing.Domain.Reporting;

namespace Ticketing.Application.Reporting;

/// <summary>
/// The reports spec section 12.7 defines. Controllers map a request to one call here.
/// </summary>
/// <param name="reporting">Reporting reads.</param>
/// <param name="tenantContext">The organization the caller acts for.</param>
public sealed class ReportService(
    IReportingRepository reporting,
    ITenantContext tenantContext)
{
    /// <summary>Units, money and refunds, grouped as asked.</summary>
    /// <param name="query">What to include and how to group it.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The report, or a range error.</returns>
    public async Task<Result<ReportResponse<SalesReportRow>>> SalesAsync(
        SalesReportQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        var range = ValidateRange(query.From, query.To);
        if (range.IsFailure)
        {
            return Result<ReportResponse<SalesReportRow>>.Failure(range.Error);
        }

        var sales = await reporting
            .ReadSalesAsync(tenantContext.OrganizationId, query, cancellationToken)
            .ConfigureAwait(false);

        return Result<ReportResponse<SalesReportRow>>.Success(
            new ReportResponse<SalesReportRow>(
                query.From,
                query.To,
                sales.Rows,
                sales.ComputedAt));
    }

    /// <summary>Refunds and voids, with the reason and the actor on each row.</summary>
    /// <param name="from">First venue-local day, inclusive.</param>
    /// <param name="to">Last venue-local day, inclusive.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The report, or a range error.</returns>
    public async Task<Result<ReportResponse<RefundReportRow>>> RefundsAsync(
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken)
    {
        var range = ValidateRange(from, to);
        if (range.IsFailure)
        {
            return Result<ReportResponse<RefundReportRow>>.Failure(range.Error);
        }

        var rows = await reporting
            .ReadRefundsAsync(tenantContext.OrganizationId, from, to, cancellationToken)
            .ConfigureAwait(false);

        // Read from source, so there is no rollup pass to date it against.
        return Result<ReportResponse<RefundReportRow>>.Success(
            new ReportResponse<RefundReportRow>(from, to, rows, ComputedAt: null));
    }

    /// <summary>Scanned versus sold, with no-shows and duplicates.</summary>
    /// <param name="from">First venue-local day, inclusive.</param>
    /// <param name="to">Last venue-local day, inclusive.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The report, or a range error.</returns>
    public async Task<Result<ReportResponse<RedemptionReportRow>>> RedemptionsAsync(
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken)
    {
        var range = ValidateRange(from, to);
        if (range.IsFailure)
        {
            return Result<ReportResponse<RedemptionReportRow>>.Failure(range.Error);
        }

        var rows = await reporting
            .ReadRedemptionsAsync(tenantContext.OrganizationId, from, to, cancellationToken)
            .ConfigureAwait(false);

        return Result<ReportResponse<RedemptionReportRow>>.Success(
            new ReportResponse<RedemptionReportRow>(from, to, rows, ComputedAt: null));
    }

    /// <summary>Capacity, holds and sales per pool, with the drift check.</summary>
    /// <param name="from">First venue-local day, inclusive.</param>
    /// <param name="to">Last venue-local day, inclusive.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The report, or a range error.</returns>
    public async Task<Result<ReportResponse<InventoryUtilizationRow>>> InventoryUtilizationAsync(
        DateOnly from,
        DateOnly to,
        CancellationToken cancellationToken)
    {
        var range = ValidateRange(from, to);
        if (range.IsFailure)
        {
            return Result<ReportResponse<InventoryUtilizationRow>>.Failure(range.Error);
        }

        var rows = await reporting
            .ReadInventoryUtilizationAsync(
                tenantContext.OrganizationId,
                from,
                to,
                cancellationToken)
            .ConfigureAwait(false);

        return Result<ReportResponse<InventoryUtilizationRow>>.Success(
            new ReportResponse<InventoryUtilizationRow>(from, to, rows, ComputedAt: null));
    }

    /// <summary>What each partner sold, and what is owed in which direction.</summary>
    /// <param name="from">First venue-local day, inclusive.</param>
    /// <param name="to">Last venue-local day, inclusive.</param>
    /// <param name="partnerId">One partner, or null for all.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The report, or a range error.</returns>
    public async Task<Result<ReportResponse<PartnerStatementRow>>> PartnerStatementsAsync(
        DateOnly from,
        DateOnly to,
        Guid? partnerId,
        CancellationToken cancellationToken)
    {
        var range = ValidateRange(from, to);
        if (range.IsFailure)
        {
            return Result<ReportResponse<PartnerStatementRow>>.Failure(range.Error);
        }

        var rows = await reporting
            .ReadPartnerStatementsAsync(
                tenantContext.OrganizationId,
                from,
                to,
                partnerId,
                cancellationToken)
            .ConfigureAwait(false);

        return Result<ReportResponse<PartnerStatementRow>>.Success(
            new ReportResponse<PartnerStatementRow>(from, to, rows, ComputedAt: null));
    }

    private static Result ValidateRange(DateOnly from, DateOnly to)
    {
        if (to < from)
        {
            return Result.Failure(ReportingErrors.RangeInvalid);
        }

        return to.DayNumber - from.DayNumber >= ReportLimits.MaxRangeDays
            ? Result.Failure(ReportingErrors.RangeInvalid)
            : Result.Success();
    }
}
