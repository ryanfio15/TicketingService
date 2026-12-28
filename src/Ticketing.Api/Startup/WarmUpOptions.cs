using System.ComponentModel.DataAnnotations;

namespace Ticketing.Api.Startup;

/// <summary>What the API prepares before it accepts requests.</summary>
public sealed class WarmUpOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "WarmUp";

    /// <summary>
    /// Connections to open to each database first. 0, the default, starts at once without preparing
    /// anything. Set it where instances are added under load.
    /// </summary>
    [Range(0, 100)]
    public int ConnectionsPerShard { get; set; }

    /// <summary>Seconds to spend at most. After that the API starts anyway.</summary>
    [Range(1, 120)]
    public int TimeoutSeconds { get; set; } = 20;
}
