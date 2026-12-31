using Ticketing.Application.Abstractions;
using Ticketing.Application.Common;
using Ticketing.Contracts;
using Ticketing.Domain.Common;
using Ticketing.Domain.Reporting;

namespace Ticketing.Application.Reporting;

/// <summary>
/// The reports spec section 12.7 defines. Controllers map a request to one call here.
/// </summary>
/// <param name="reporting">Reporting reads.</param>
/// <param name="status">How current what they read is.</param>
/// <param name="tenantContext">The organization the caller acts for.</param>
public sealed class ReportService(
    IReportingRepository reporting,
    IReportingStatus status,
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

        var source = await CheckAsync(query.From, query.To, query.VenueId, cancellationToken)
            .ConfigureAwait(false);
        if (source.IsFailure)
        {
            return Result<ReportResponse<SalesReportRow>>.Failure(source.Error);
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
    /// <param name="venueId">Only this venue, or null for all.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The report, or a range error.</returns>
    public async Task<Result<ReportResponse<RefundReportRow>>> RefundsAsync(
        DateOnly from,
        DateOnly to,
        Guid? venueId,
        CancellationToken cancellationToken)
    {
        var source = await CheckAsync(from, to, venueId, cancellationToken)
            .ConfigureAwait(false);
        if (source.IsFailure)
        {
            return Result<ReportResponse<RefundReportRow>>.Failure(source.Error);
        }

        var rows = await reporting
            .ReadRefundsAsync(tenantContext.OrganizationId, from, to, venueId, cancellationToken)
            .ConfigureAwait(false);

        return Result<ReportResponse<RefundReportRow>>.Success(
            new ReportResponse<RefundReportRow>(from, to, rows, source.Value));
    }

    /// <summary>Scanned versus sold, with no-shows and duplicates.</summary>
    /// <param name="from">First venue-local day, inclusive.</param>
    /// <param name="to">Last venue-local day, inclusive.</param>
    /// <param name="venueId">Only this venue, or null for all.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The report, or a range error.</returns>
    public async Task<Result<ReportResponse<RedemptionReportRow>>> RedemptionsAsync(
        DateOnly from,
        DateOnly to,
        Guid? venueId,
        CancellationToken cancellationToken)
    {
        var source = await CheckAsync(from, to, venueId, cancellationToken)
            .ConfigureAwait(false);
        if (source.IsFailure)
        {
            return Result<ReportResponse<RedemptionReportRow>>.Failure(source.Error);
        }

        var rows = await reporting
            .ReadRedemptionsAsync(tenantContext.OrganizationId, from, to, venueId, cancellationToken)
            .ConfigureAwait(false);

        return Result<ReportResponse<RedemptionReportRow>>.Success(
            new ReportResponse<RedemptionReportRow>(from, to, rows, source.Value));
    }

    /// <summary>Capacity, holds and sales per pool, with the drift check.</summary>
    /// <param name="from">First venue-local day, inclusive.</param>
    /// <param name="to">Last venue-local day, inclusive.</param>
    /// <param name="venueId">Only this venue, or null for all.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The report, or a range error.</returns>
    public async Task<Result<ReportResponse<InventoryUtilizationRow>>> InventoryUtilizationAsync(
        DateOnly from,
        DateOnly to,
        Guid? venueId,
        CancellationToken cancellationToken)
    {
        var source = await CheckAsync(from, to, venueId, cancellationToken)
            .ConfigureAwait(false);
        if (source.IsFailure)
        {
            return Result<ReportResponse<InventoryUtilizationRow>>.Failure(source.Error);
        }

        var rows = await reporting
            .ReadInventoryUtilizationAsync(
                tenantContext.OrganizationId,
                from,
                to,
                venueId,
                cancellationToken)
            .ConfigureAwait(false);

        return Result<ReportResponse<InventoryUtilizationRow>>.Success(
            new ReportResponse<InventoryUtilizationRow>(from, to, rows, source.Value));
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
        var source = await CheckAsync(from, to, venueId: null, cancellationToken)
            .ConfigureAwait(false);
        if (source.IsFailure)
        {
            return Result<ReportResponse<PartnerStatementRow>>.Failure(source.Error);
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
            new ReportResponse<PartnerStatementRow>(from, to, rows, source.Value));
    }

    /// <summary>Paid orders whose tax came from a fallback rate, oldest first (ADR 0005).</summary>
    /// <param name="cursor">Where to continue from, or null to start.</param>
    /// <param name="limit">Page size.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A page of orders, or a cursor error.</returns>
    public async Task<Result<Page<TaxReviewRow>>> TaxReviewAsync(
        string? cursor,
        int? limit,
        CancellationToken cancellationToken)
    {
        var after = Cursor.DecodeTimestamped(cursor);
        if (after.IsFailure)
        {
            return Result<Page<TaxReviewRow>>.Failure(after.Error);
        }

        var ready = await status.CheckAsync(cancellationToken).ConfigureAwait(false);
        if (ready.IsFailure)
        {
            return Result<Page<TaxReviewRow>>.Failure(ready.Error);
        }

        var pageSize = PageLimits.Clamp(limit);

        var rows = await reporting
            .ReadTaxReviewAsync(
                tenantContext.OrganizationId, after.Value, pageSize + 1, cancellationToken)
            .ConfigureAwait(false);

        var page = rows.Take(pageSize).ToList();

        return Result<Page<TaxReviewRow>>.Success(new Page<TaxReviewRow>(
            page,
            rows.Count > pageSize ? Cursor.Encode(page[^1].ConfirmedAt, page[^1].OrderId) : null));
    }

    /// <summary>Checks what was asked for, and how current the answer will be.</summary>
    private async Task<Result<DateTimeOffset?>> CheckAsync(
        DateOnly from,
        DateOnly to,
        Guid? venueId,
        CancellationToken cancellationToken)
    {
        var range = ValidateRange(from, to);

        if (range.IsFailure)
        {
            return Result<DateTimeOffset?>.Failure(range.Error);
        }

        if (venueId is { } id
            && !await reporting
                .VenueExistsAsync(tenantContext.OrganizationId, id, cancellationToken)
                .ConfigureAwait(false))
        {
            return Result<DateTimeOffset?>.Failure(ReportingErrors.VenueNotFound);
        }

        return await status.CheckAsync(cancellationToken).ConfigureAwait(false);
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
