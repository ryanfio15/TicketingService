using Ticketing.Application.Abstractions;
using Ticketing.Application.Reporting;
using Ticketing.Application.Sharding;
using Ticketing.Domain.Common;
using Ticketing.Domain.Reconciliation;

namespace Ticketing.Application.Reconciliation;

/// <summary>
/// Reading and closing reconciliation findings (spec section 12.7).
/// </summary>
/// <param name="reconciliation">Finding persistence.</param>
/// <param name="reporting">Whether the list can be read yet.</param>
/// <param name="router">Finds the database holding what is asked for.</param>
/// <param name="unitOfWork">Commit point.</param>
/// <param name="auditLog">Audit trail.</param>
/// <param name="currentActor">Who is acting, recorded on a resolution.</param>
/// <param name="tenantContext">The organization the caller acts for.</param>
/// <param name="timeProvider">The clock.</param>
public sealed class ReconciliationReadService(
    IReconciliationRepository reconciliation,
    IReportingStatus reporting,
    IShardRouter router,
    IUnitOfWork unitOfWork,
    IAuditLog auditLog,
    ICurrentActor currentActor,
    ITenantContext tenantContext,
    TimeProvider timeProvider)
{
    /// <summary>Most findings a single page returns.</summary>
    public const int MaxPageSize = 200;

    /// <summary>Lists the organization's findings, most recently seen first.</summary>
    /// <param name="openOnly">Whether to exclude resolved findings. Defaults to true.</param>
    /// <param name="limit">Page size, clamped to <see cref="MaxPageSize"/>.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The findings.</returns>
    public async Task<Result<IReadOnlyList<ReconciliationFindingResponse>>> ListAsync(
        bool openOnly,
        int? limit,
        CancellationToken cancellationToken)
    {
        var ready = await reporting.CheckAsync(cancellationToken).ConfigureAwait(false);
        if (ready.IsFailure)
        {
            return Result<IReadOnlyList<ReconciliationFindingResponse>>.Failure(ready.Error);
        }

        var rows = await reconciliation
            .ListAsync(
                tenantContext.OrganizationId,
                openOnly,
                Math.Clamp(limit ?? 50, 1, MaxPageSize),
                cancellationToken)
            .ConfigureAwait(false);

        return Result<IReadOnlyList<ReconciliationFindingResponse>>.Success(
            rows.Select(ToResponse).ToList());
    }

    /// <summary>Closes a finding that somebody has dealt with.</summary>
    /// <param name="id">The finding.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The closed finding, or <see cref="ReconciliationErrors.NotFound"/>.</returns>
    /// <remarks>
    /// Resolving is a record of a decision, not a fix. If the discrepancy is still there, the next
    /// pass reopens it — which is deliberate: the one case worth protecting against is a person
    /// looking at a real problem, concluding it was fine, and being wrong.
    /// </remarks>
    public async Task<Result<ReconciliationFindingResponse>> ResolveAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        await router
            .RouteToHolderAsync(ShardRecord.ReconciliationFinding, id.ToString(), cancellationToken)
            .ConfigureAwait(false);

        var finding = await reconciliation
            .GetAsync(tenantContext.OrganizationId, id, cancellationToken)
            .ConfigureAwait(false);

        if (finding is null)
        {
            return Result<ReconciliationFindingResponse>.Failure(ReconciliationErrors.NotFound);
        }

        finding.Resolve(currentActor.ActorId, timeProvider.GetUtcNow());

        // Closing a money discrepancy by hand is exactly the sort of action invariant 9 exists
        // for: somebody decided this one did not need chasing, and that decision needs an owner.
        auditLog.Record(
            nameof(ReconciliationFinding),
            finding.Id.ToString(),
            "Resolved",
            after: System.Text.Json.JsonSerializer.Serialize(new
            {
                kind = finding.Kind.ToString(),
                reference = finding.Reference,
            }));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<ReconciliationFindingResponse>.Success(ToResponse(finding));
    }

    private static ReconciliationFindingResponse ToResponse(ReconciliationFinding finding) => new(
        finding.Id,
        finding.Kind,
        finding.Reference,
        finding.Detail,
        finding.ExpectedAmount,
        finding.ActualAmount,
        finding.Currency,
        finding.FirstDetectedAt,
        finding.LastDetectedAt,
        finding.OccurrenceCount,
        finding.ResolvedAt,
        finding.ResolvedBy);
}

/// <summary>A reconciliation discrepancy as returned by the API.</summary>
/// <param name="Id">Identity.</param>
/// <param name="Kind">What kind of discrepancy it is.</param>
/// <param name="Reference">What it is about: a payment reference, a pool id, a refund id.</param>
/// <param name="Detail">A readable explanation.</param>
/// <param name="ExpectedAmount">What this system expected, where amounts are compared.</param>
/// <param name="ActualAmount">What the other side reported, where amounts are compared.</param>
/// <param name="Currency">The currency of those amounts, when there are any.</param>
/// <param name="FirstDetectedAt">When it was first seen.</param>
/// <param name="LastDetectedAt">When it was most recently seen.</param>
/// <param name="OccurrenceCount">
/// How many passes have found it. A number climbing day after day is the signal that something
/// is not being dealt with, which a single timestamp would not show.
/// </param>
/// <param name="ResolvedAt">When it was closed, or null while open.</param>
/// <param name="ResolvedBy">
/// Who closed it, or null when a later pass simply stopped finding it. The distinction matters:
/// one is a decision somebody owns, the other is a problem that went away.
/// </param>
public sealed record ReconciliationFindingResponse(
    Guid Id,
    ReconciliationFindingKind Kind,
    string Reference,
    string Detail,
    decimal? ExpectedAmount,
    decimal? ActualAmount,
    string? Currency,
    DateTimeOffset FirstDetectedAt,
    DateTimeOffset LastDetectedAt,
    int OccurrenceCount,
    DateTimeOffset? ResolvedAt,
    string? ResolvedBy);
