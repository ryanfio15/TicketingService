using System.ComponentModel.DataAnnotations;

namespace Ticketing.Worker.Webhooks;

/// <summary>Settings for outbound webhook delivery (docs/design/phase1.md sections 8 and 13).</summary>
public sealed class WebhookDeliveryOptions
{
    /// <summary>Configuration section these settings bind to.</summary>
    public const string SectionName = "WebhookDelivery";

    /// <summary>
    /// How often the job runs, in seconds.
    /// </summary>
    /// <remarks>
    /// Spec section 13 lists webhook delivery as "continuous". Two seconds is the practical
    /// reading of that for a polling worker, and matches the outbox dispatcher it follows: a
    /// partner hears about an order a few seconds after the buyer does.
    /// </remarks>
    [Range(1, 300)]
    public int IntervalSeconds { get; set; } = 2;

    /// <summary>Most outbox events fanned out at a time. Repeated while batches are full.</summary>
    [Range(1, 1_000)]
    public int FanOutBatchSize { get; set; } = 500;

    /// <summary>Most deliveries attempted at a time. Repeated while batches are full.</summary>
    [Range(1, 5_000)]
    public int DispatchBatchSize { get; set; } = 1_000;

    /// <summary>
    /// Most of a batch that may go to one partner, so a long queue for one leaves room for others.
    /// </summary>
    [Range(1, 5_000)]
    public int PartnerBatchSize { get; set; } = 200;

    /// <summary>Most requests in flight at once, across all partners.</summary>
    [Range(1, 1_000)]
    public int Concurrency { get; set; } = 100;

    /// <summary>
    /// Most requests in flight at once to one partner. This sets how fast one partner can be sent
    /// events: at 20, a partner that answers in 100 ms receives up to 200 a second.
    /// </summary>
    [Range(1, 1_000)]
    public int PartnerConcurrency { get; set; } = 20;
}
