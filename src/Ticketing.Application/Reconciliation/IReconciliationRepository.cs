using Ticketing.Domain.Reconciliation;

namespace Ticketing.Application.Reconciliation;

/// <summary>
/// Persistence for reconciliation findings, and the reads the three checks need
/// (spec section 12.7).
/// </summary>
/// <remarks>
/// Cross-tenant by design, because the daily job runs for every organization at once and has no
/// ambient tenant. Each method takes or returns the organization explicitly (ADR 0007).
/// </remarks>
public interface IReconciliationRepository
{
    /// <summary>
    /// Settled payments and refunds this database recorded in a window, across every tenant.
    /// </summary>
    /// <param name="from">Start of the window, inclusive.</param>
    /// <param name="to">End of the window, exclusive.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>What this system believes moved.</returns>
    Task<IReadOnlyList<RecordedSettlement>> ListRecordedSettlementsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken);

    /// <summary>Pools whose sold counter disagrees with the admissions that exist.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>One row per pool that is out, across every tenant.</returns>
    /// <remarks>
    /// Only slots that have started or are imminent. A pool for a slot still selling changes
    /// under the query, and comparing a counter with a count across two statements would report
    /// drift that is really just concurrency.
    /// </remarks>
    Task<IReadOnlyList<InventoryDrift>> ListInventoryDriftAsync(
        CancellationToken cancellationToken);

    /// <summary>
    /// The organization a payment belongs to, so a provider-side extra can be attributed.
    /// </summary>
    /// <param name="providerRef">The provider's payment reference.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The organization, or null when nothing here knows the reference.</returns>
    Task<Guid?> FindOrganizationForPaymentAsync(
        string providerRef,
        CancellationToken cancellationToken);

    /// <summary>Records a finding, or notes that an existing one was found again.</summary>
    /// <param name="finding">The newly detected finding.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when this was the first time it was seen.</returns>
    Task<bool> UpsertAsync(ReconciliationFinding finding, CancellationToken cancellationToken);

    /// <summary>
    /// Closes open findings of a kind that the latest pass did not find again.
    /// </summary>
    /// <param name="kind">The kind the pass covered.</param>
    /// <param name="stillOpenFingerprints">Fingerprints the pass found this time.</param>
    /// <param name="resolvedAt">When the pass ran.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>How many were closed.</returns>
    /// <remarks>
    /// Scoped to one kind on purpose. A pass that could not run a check — an unreachable provider,
    /// say — must not close that check's findings by having found none, so each check closes only
    /// its own and only when it actually ran.
    /// </remarks>
    Task<int> ResolveMissingAsync(
        ReconciliationFindingKind kind,
        IReadOnlyCollection<string> stillOpenFingerprints,
        DateTimeOffset resolvedAt,
        CancellationToken cancellationToken);

    /// <summary>Lists findings for the admin API.</summary>
    /// <param name="organizationId">The tenant.</param>
    /// <param name="openOnly">Whether to exclude resolved findings.</param>
    /// <param name="limit">Maximum rows.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The findings, most recently seen first.</returns>
    Task<IReadOnlyList<ReconciliationFinding>> ListAsync(
        Guid organizationId,
        bool openOnly,
        int limit,
        CancellationToken cancellationToken);

    /// <summary>Loads one finding for modification.</summary>
    /// <param name="organizationId">The tenant.</param>
    /// <param name="id">The finding.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The tracked finding, or null.</returns>
    Task<ReconciliationFinding?> GetAsync(
        Guid organizationId,
        Guid id,
        CancellationToken cancellationToken);
}

/// <summary>A payment or refund as this database records it.</summary>
/// <param name="OrganizationId">Owning tenant.</param>
/// <param name="ProviderRef">The provider's payment reference.</param>
/// <param name="Amount">How much this system believes moved.</param>
/// <param name="Currency">The currency.</param>
/// <param name="IsRefund">Whether it was money going back.</param>
/// <param name="OccurredAt">When this system recorded it.</param>
public sealed record RecordedSettlement(
    Guid OrganizationId,
    string ProviderRef,
    decimal Amount,
    string Currency,
    bool IsRefund,
    DateTimeOffset OccurredAt);

/// <summary>A pool whose counter and admissions disagree.</summary>
/// <param name="OrganizationId">Owning tenant.</param>
/// <param name="PoolId">The pool.</param>
/// <param name="SlotId">The slot it belongs to.</param>
/// <param name="ChannelId">The channel it is allotted to, or null for the shared pool.</param>
/// <param name="Sold">What the counter says.</param>
/// <param name="LiveTickets">What actually exists.</param>
public sealed record InventoryDrift(
    Guid OrganizationId,
    Guid PoolId,
    Guid SlotId,
    Guid? ChannelId,
    int Sold,
    int LiveTickets);
