using System.ComponentModel.DataAnnotations;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>Limits for moving slices.</summary>
public sealed class SliceMoverOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "SliceMover";

    /// <summary>
    /// The longest buyers may have to wait, in milliseconds. A move that needs longer is undone and tried
    /// again later.
    /// </summary>
    [Range(1_500, 9_000)]
    public int LongestPauseMilliseconds { get; set; } = 5_000;

    /// <summary>
    /// How long requests that are already running get to finish, in milliseconds. Longer than the quarter of
    /// a second for which other processes trust what they know.
    /// </summary>
    [Range(300, 5_000)]
    public int GraceMilliseconds { get; set; } = 1_000;

    /// <summary>Attempts before a move is given up.</summary>
    [Range(1, 100)]
    public int MaxAttempts { get; set; } = 5;

    /// <summary>How long to wait after the first failed attempt, in seconds. It doubles after each one.</summary>
    /// <remarks>
    /// Every attempt that gets as far as the pause makes buyers wait for it, so attempt after attempt at the
    /// same interval costs them more than it is likely to gain.
    /// </remarks>
    [Range(0, 86_400)]
    public int RetryAfterSeconds { get; set; } = 60;

    /// <summary>The longest that wait grows to, in seconds.</summary>
    [Range(0, 86_400)]
    public int LongestRetrySeconds { get; set; } = 900;

    /// <summary>Days for which the old copy is kept after a move.</summary>
    [Range(1, 365)]
    public int KeepOldCopyDays { get; set; } = 7;
}
