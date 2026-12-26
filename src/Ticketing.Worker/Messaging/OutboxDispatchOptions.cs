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

    /// <summary>
    /// Most events read at once. A pass reads another batch straight away while they come back full.
    /// </summary>
    [Range(1, 1_000)]
    public int BatchSize { get; set; } = 100;

    /// <summary>
    /// How many times the broker may refuse a message before the dispatcher stops trying it. An
    /// unreachable broker does not count.
    /// </summary>
    /// <remarks>
    /// Past this it is skipped but never deleted. A message nobody can publish is evidence — of a
    /// message over the broker's size limit, for example — and dropping it would destroy the only
    /// record that a partner was never told something.
    /// </remarks>
    [Range(1, 100)]
    public int MaxAttempts { get; set; } = 10;
}
