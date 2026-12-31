namespace Ticketing.Application.Reporting;

// Stayed behind when the report contracts moved to Ticketing.Contracts (ADR 0029): the shapes are
// the contract, but how much a caller may ask for at once is a rule this API enforces.

/// <summary>Limits on what a single report may ask for.</summary>
public static class ReportLimits
{
    /// <summary>Longest range a single report may cover, in days.</summary>
    /// <remarks>
    /// A year and a day, so a full calendar year inclusive of both ends fits. Anything longer is
    /// an export rather than a report, and would hold a connection open long enough to matter.
    /// </remarks>
    public const int MaxRangeDays = 366;
}
