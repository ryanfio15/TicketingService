using System.ComponentModel.DataAnnotations;

namespace Ticketing.Worker.Messaging;

/// <summary>Settings for the outbox dispatcher (docs/design/phase1.md section 13).</summary>
public sealed class OutboxDispatchOptions
{
    /// <summary>Configuration section these settings bind to.</summary>
    public const string SectionName = "OutboxDispatch";

    /// <summary>How often the dispatcher runs, in seconds.</summary>
    /// <remarks>
    /// Two seconds, because this is the delay between a buyer's order confirming and a partner
    /// hearing about it. Long enough not to poll an empty table constantly, short enough that no
    /// integration notices.
    /// </remarks>
    [Range(1, 300)]
    public int IntervalSeconds { get; set; } = 2;

    /// <summary>Most events published per pass.</summary>
    [Range(1, 1_000)]
    public int BatchSize { get; set; } = 100;

    /// <summary>
    /// How many times a message may fail before the dispatcher stops trying it.
    /// </summary>
    /// <remarks>
    /// Past this it is skipped but never deleted. A message nobody can publish is evidence — of a
    /// malformed payload, or a broker misconfiguration — and dropping it would destroy the only
    /// record that a partner was never told something.
    /// </remarks>
    [Range(1, 100)]
    public int MaxAttempts { get; set; } = 10;
}
