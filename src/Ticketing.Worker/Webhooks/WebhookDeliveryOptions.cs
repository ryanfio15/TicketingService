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

    /// <summary>Most outbox events fanned out per pass.</summary>
    [Range(1, 1_000)]
    public int FanOutBatchSize { get; set; } = 100;

    /// <summary>
    /// Most deliveries attempted per pass.
    /// </summary>
    /// <remarks>
    /// Smaller than the fan-out batch on purpose. Each attempt is a request to somebody else's
    /// server, and a pass that tries to make several hundred of them holds its scope open for
    /// as long as the slowest subscriber takes.
    /// </remarks>
    [Range(1, 500)]
    public int DispatchBatchSize { get; set; } = 25;
}
