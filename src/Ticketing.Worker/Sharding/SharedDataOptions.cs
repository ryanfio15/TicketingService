using System.ComponentModel.DataAnnotations;

namespace Ticketing.Worker.Sharding;

/// <summary>Settings for the shared data copy (docs/design/phase2-scale-out.md section 3).</summary>
public sealed class SharedDataOptions
{
    /// <summary>Configuration section these settings bind to.</summary>
    public const string SectionName = "SharedData";

    /// <summary>How often every shard is brought up to date, in seconds.</summary>
    /// <remarks>
    /// This is how long a shard that missed an edit can go on using the old one, for example selling
    /// through a channel that was suspended while the shard was unreachable.
    /// </remarks>
    [Range(5, 3_600)]
    public int IntervalSeconds { get; set; } = 60;
}
