namespace Ticketing.Application.Webhooks;

/// <summary>How much one dispatch pass may do, and how much of that at once.</summary>
/// <param name="BatchSize">Most deliveries attempted in the pass.</param>
/// <param name="PartnerBatchSize">
/// Most of those for one partner, so a partner with a long queue leaves room for the others.
/// </param>
/// <param name="Concurrency">Most requests in flight at once.</param>
/// <param name="PartnerConcurrency">Most requests in flight at once to one partner.</param>
public sealed record WebhookDispatchLimits(
    int BatchSize,
    int PartnerBatchSize,
    int Concurrency,
    int PartnerConcurrency);
