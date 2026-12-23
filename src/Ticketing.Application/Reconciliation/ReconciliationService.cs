using System.Globalization;
using Ticketing.Application.Orders;
using Ticketing.Application.Payments;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Reconciliation;

namespace Ticketing.Application.Reconciliation;

/// <summary>
/// The daily reconciliation checks (spec section 12.7).
/// </summary>
/// <param name="reconciliation">Finding persistence and the comparison reads.</param>
/// <param name="refunds">Refund persistence, for the stuck-pending sweep.</param>
/// <param name="gateway">The payment provider.</param>
/// <param name="timeProvider">The clock.</param>
/// <remarks>
/// Three checks, each independent, because one being unable to run must not stop the others. The
/// payments check in particular depends on a third party, and an unreachable provider has to mean
/// "this check did not run" rather than "every payment is missing" — a false list is worse than
/// no list, because Finance stops trusting it.
/// </remarks>
public sealed class ReconciliationService(
    IReconciliationRepository reconciliation,
    IRefundRepository refunds,
    IPaymentGateway gateway,
    TimeProvider timeProvider)
{
    /// <summary>
    /// How long a refund may sit <c>Pending</c> before it is treated as stuck.
    /// </summary>
    /// <remarks>
    /// Long enough that a refund committed moments ago and about to be sent is not flagged, short
    /// enough that a buyer is not left waiting on money. The provider call happens immediately
    /// after the commit in the normal path, so anything still pending after this did not get made.
    /// </remarks>
    public static readonly TimeSpan StuckRefundAge = TimeSpan.FromMinutes(10);

    /// <summary>Runs every check over a window.</summary>
    /// <param name="from">Start of the window, inclusive.</param>
    /// <param name="to">End of the window, exclusive.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>What each check found.</returns>
    public async Task<ReconciliationSummary> RunAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        var payments = await ReconcilePaymentsAsync(from, to, cancellationToken)
            .ConfigureAwait(false);

        var inventory = await ReconcileInventoryAsync(cancellationToken).ConfigureAwait(false);
        var stuck = await RetryStuckRefundsAsync(cancellationToken).ConfigureAwait(false);

        return new ReconciliationSummary(payments, inventory, stuck);
    }

    /// <summary>
    /// Matches this database's settled payments and refunds against the provider's ledger.
    /// </summary>
    /// <param name="from">Start of the window, inclusive.</param>
    /// <param name="to">End of the window, exclusive.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>What the check found, or that it could not run.</returns>
    public async Task<PaymentCheckResult> ReconcilePaymentsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken)
    {
        var providerSide = await gateway
            .ListSettlementsAsync(from, to, cancellationToken)
            .ConfigureAwait(false);

        if (providerSide.IsFailure)
        {
            // The check did not run. Nothing is flagged and nothing is resolved, because both
            // would be assertions about a comparison that never happened.
            return new PaymentCheckResult(Ran: false, 0, 0, 0);
        }

        var now = timeProvider.GetUtcNow();

        var recorded = await reconciliation
            .ListRecordedSettlementsAsync(from, to, cancellationToken)
            .ConfigureAwait(false);

        // Summed per payment and direction rather than keyed one-to-one. A payment can be
        // refunded in parts, so one charge legitimately has several refund transactions on both
        // sides, and pairing them individually is both wrong and impossible — the two systems
        // split a refund differently and there is no shared identifier per part. Comparing totals
        // is the comparison that actually means something.
        //
        // The one-to-one version threw on the first order with two partial refunds, which took
        // the whole pass down for every tenant. Found by running the full suite, not by reading.
        var ourSide = Aggregate(
            recorded.Select(settlement => (
                Key: Key(settlement.ProviderRef, settlement.IsRefund),
                settlement.OrganizationId,
                settlement.ProviderRef,
                settlement.Amount,
                settlement.Currency,
                settlement.IsRefund)));

        var theirSide = Aggregate(
            providerSide.Value.Select(settlement => (
                Key: Key(settlement.ProviderRef, settlement.IsRefund),
                OrganizationId: Guid.Empty,
                settlement.ProviderRef,
                settlement.Amount.Amount,
                Currency: settlement.Amount.Currency.Code,
                settlement.IsRefund)));

        var fingerprints = new List<string>();
        var missing = 0;
        var extra = 0;
        var mismatched = 0;

        foreach (var (key, ours) in ourSide)
        {
            if (!theirSide.TryGetValue(key, out var theirs))
            {
                // The serious direction: this system believes money moved and the provider has no
                // record, so an order may be confirmed and admissions issued against nothing.
                missing += await RecordAsync(
                    ours.OrganizationId,
                    ReconciliationFindingKind.MissingAtProvider,
                    $"missing:{key}",
                    ours.ProviderRef,
                    ours.IsRefund
                        ? "A refund recorded here is not in the provider's ledger."
                        : "A payment recorded here is not in the provider's ledger.",
                    now,
                    fingerprints,
                    ours.Amount,
                    null,
                    ours.Currency,
                    cancellationToken).ConfigureAwait(false);

                continue;
            }

            if (theirs.Amount != ours.Amount)
            {
                mismatched += await RecordAsync(
                    ours.OrganizationId,
                    ReconciliationFindingKind.AmountMismatch,
                    $"mismatch:{key}",
                    ours.ProviderRef,
                    "This system and the provider disagree about how much moved.",
                    now,
                    fingerprints,
                    ours.Amount,
                    theirs.Amount,
                    ours.Currency,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (var (key, theirs) in theirSide)
        {
            if (ourSide.ContainsKey(key))
            {
                continue;
            }

            // Attributed through the payment reference where possible. A transaction for a
            // reference this system has never seen cannot be attributed to a tenant at all, and
            // is left for the operator rather than filed under an arbitrary organization.
            var organizationId = await reconciliation
                .FindOrganizationForPaymentAsync(theirs.ProviderRef, cancellationToken)
                .ConfigureAwait(false);

            if (organizationId is not { } tenant)
            {
                continue;
            }

            extra += await RecordAsync(
                tenant,
                ReconciliationFindingKind.ExtraAtProvider,
                $"extra:{key}",
                theirs.ProviderRef,
                theirs.IsRefund
                    ? "The provider reports a refund this system has no record of."
                    : "The provider reports a payment this system has no record of.",
                now,
                fingerprints,
                null,
                theirs.Amount,
                theirs.Currency,
                cancellationToken).ConfigureAwait(false);
        }

        // Only now that the check has actually run do stale findings get closed.
        foreach (var kind in (ReconciliationFindingKind[])
        [
            ReconciliationFindingKind.MissingAtProvider,
            ReconciliationFindingKind.ExtraAtProvider,
            ReconciliationFindingKind.AmountMismatch,
        ])
        {
            await reconciliation
                .ResolveMissingAsync(kind, fingerprints, now, cancellationToken)
                .ConfigureAwait(false);
        }

        return new PaymentCheckResult(Ran: true, missing, extra, mismatched);
    }

    /// <summary>Compares each pool's sold counter with the admissions that exist.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>How many pools were out.</returns>
    /// <remarks>
    /// Any difference is a bug, not a timing artefact: the counter and the tickets are written in
    /// the same transaction, so a disagreement means some path bypassed one of them.
    /// </remarks>
    public async Task<int> ReconcileInventoryAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();

        var drifted = await reconciliation
            .ListInventoryDriftAsync(cancellationToken)
            .ConfigureAwait(false);

        var fingerprints = new List<string>();
        var found = 0;

        foreach (var drift in drifted)
        {
            found += await RecordAsync(
                drift.OrganizationId,
                ReconciliationFindingKind.InventoryDrift,
                $"drift:{drift.PoolId}",
                drift.PoolId.ToString(),
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Pool reports {drift.Sold} sold but {drift.LiveTickets} admissions exist for slot {drift.SlotId}."),
                now,
                fingerprints,
                drift.Sold,
                drift.LiveTickets,
                null,
                cancellationToken).ConfigureAwait(false);
        }

        await reconciliation
            .ResolveMissingAsync(
                ReconciliationFindingKind.InventoryDrift,
                fingerprints,
                now,
                cancellationToken)
            .ConfigureAwait(false);

        return found;
    }

    /// <summary>
    /// Finishes refunds that were committed but never sent to the provider.
    /// </summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>How many were completed and how many are still stuck.</returns>
    /// <remarks>
    /// The gap M5 recorded and deferred here. Every refund path writes the row, commits, then
    /// calls the provider — which is what makes a crash in between recoverable, since the refund's
    /// own id is the provider's idempotency key. Nothing was making the call again, so the buyer's
    /// admissions were void, their money had not moved, and the order already read as refunded, so
    /// no other pass would ever look at it.
    ///
    /// Retried here rather than flagged, because the provider call is idempotent under that key:
    /// a refund that did reach the provider returns the same result instead of paying twice.
    /// Anything that still fails becomes a finding, which is the honest end state — money is owed
    /// and a person has to decide what to do about it.
    /// </remarks>
    public async Task<StuckRefundResult> RetryStuckRefundsAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();

        var stuck = await refunds
            .ListPendingOlderThanAsync(now - StuckRefundAge, 100, cancellationToken)
            .ConfigureAwait(false);

        var completed = 0;
        var stillStuck = 0;
        var fingerprints = new List<string>();

        foreach (var refund in stuck)
        {
            var providerRef = await refunds
                .FindProviderRefAsync(refund.OrderId, cancellationToken)
                .ConfigureAwait(false);

            if (providerRef is null)
            {
                stillStuck += await RecordStuckAsync(refund, now, fingerprints, cancellationToken)
                    .ConfigureAwait(false);

                continue;
            }

            var result = await gateway
                .RefundAsync(
                    providerRef,
                    Domain.Common.Money.Of(
                        refund.Amount,
                        Domain.Common.Currency.FromCode(refund.Currency).Value),
                    refund.Id.ToString(),
                    cancellationToken)
                .ConfigureAwait(false);

            if (result.IsSuccess)
            {
                refund.Succeed(now);
                await refunds.SaveAsync(refund, cancellationToken).ConfigureAwait(false);
                completed++;
            }
            else
            {
                stillStuck += await RecordStuckAsync(refund, now, fingerprints, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        await reconciliation
            .ResolveMissingAsync(
                ReconciliationFindingKind.RefundStuckPending,
                fingerprints,
                now,
                cancellationToken)
            .ConfigureAwait(false);

        return new StuckRefundResult(stuck.Count, completed, stillStuck);
    }

    private async Task<int> RecordStuckAsync(
        Refund refund,
        DateTimeOffset now,
        List<string> fingerprints,
        CancellationToken cancellationToken) =>
        await RecordAsync(
            refund.OrganizationId,
            ReconciliationFindingKind.RefundStuckPending,
            $"refund:{refund.Id}",
            refund.Id.ToString(),
            "A refund is committed here but the provider has not accepted it. "
            + "The buyer's admissions are invalid and their money has not moved.",
            now,
            fingerprints,
            refund.Amount,
            null,
            refund.Currency,
            cancellationToken).ConfigureAwait(false);

    private async Task<int> RecordAsync(
        Guid organizationId,
        ReconciliationFindingKind kind,
        string fingerprint,
        string reference,
        string detail,
        DateTimeOffset now,
        List<string> fingerprints,
        decimal? expected,
        decimal? actual,
        string? currency,
        CancellationToken cancellationToken)
    {
        fingerprints.Add(fingerprint);

        var finding = ReconciliationFinding.Detect(
            organizationId,
            kind,
            fingerprint,
            reference,
            detail,
            now,
            expected,
            actual,
            currency);

        if (finding.IsFailure)
        {
            return 0;
        }

        var isNew = await reconciliation
            .UpsertAsync(finding.Value, cancellationToken)
            .ConfigureAwait(false);

        return isNew ? 1 : 0;
    }

    private static string Key(string providerRef, bool isRefund) =>
        isRefund ? $"{providerRef}:refund" : $"{providerRef}:payment";

    private static Dictionary<string, SettlementTotal> Aggregate(
        IEnumerable<(string Key, Guid OrganizationId, string ProviderRef, decimal Amount,
            string Currency, bool IsRefund)> settlements) =>
        settlements
            .GroupBy(settlement => settlement.Key, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => new SettlementTotal(
                    group.Max(settlement => settlement.OrganizationId),
                    group.First().ProviderRef,
                    group.Sum(settlement => settlement.Amount),
                    group.First().Currency,
                    group.First().IsRefund),
                StringComparer.Ordinal);
}

/// <summary>
/// One payment's total movement in one direction, as one side of the comparison records it.
/// </summary>
/// <param name="OrganizationId">
/// The owning tenant, or <see cref="Guid.Empty"/> on the provider's side, which does not know
/// about tenants. Taken as the maximum across the group so a partially-attributed group still
/// carries the one real value.
/// </param>
/// <param name="ProviderRef">The payment reference both sides share.</param>
/// <param name="Amount">The total that moved, summed across partial transactions.</param>
/// <param name="Currency">The currency.</param>
/// <param name="IsRefund">Whether this is the refund direction.</param>
internal sealed record SettlementTotal(
    Guid OrganizationId,
    string ProviderRef,
    decimal Amount,
    string Currency,
    bool IsRefund);

/// <summary>What a full reconciliation pass found.</summary>
/// <param name="Payments">The payments check.</param>
/// <param name="InventoryDrifts">Pools whose counter and admissions disagree.</param>
/// <param name="StuckRefunds">The stuck-refund sweep.</param>
public sealed record ReconciliationSummary(
    PaymentCheckResult Payments,
    int InventoryDrifts,
    StuckRefundResult StuckRefunds);

/// <summary>What the payments check found.</summary>
/// <param name="Ran">
/// False when the provider could not be reached. Nothing was flagged or resolved, because both
/// would describe a comparison that never happened.
/// </param>
/// <param name="MissingAtProvider">Recorded here, absent there.</param>
/// <param name="ExtraAtProvider">Present there, absent here.</param>
/// <param name="AmountMismatches">Both sides, different amounts.</param>
public sealed record PaymentCheckResult(
    bool Ran,
    int MissingAtProvider,
    int ExtraAtProvider,
    int AmountMismatches);

/// <summary>What the stuck-refund sweep did.</summary>
/// <param name="Found">Refunds that had been pending too long.</param>
/// <param name="Completed">Successfully sent to the provider on this pass.</param>
/// <param name="StillStuck">Still unsent, and now findings for Finance.</param>
public sealed record StuckRefundResult(int Found, int Completed, int StillStuck);
