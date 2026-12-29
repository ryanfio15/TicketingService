using Ticketing.Domain.Common;

namespace Ticketing.Application.Reporting;

/// <summary>Whether lists and reports can be read, and how current they are (ADR 0021).</summary>
public interface IReportingStatus
{
    /// <summary>Asks how current the reporting database is.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// When the least current database was last copied. Null when there is no reporting database, because
    /// everything is then read from the source. <c>REPORTING_NOT_READY</c> while the first copy runs.
    /// </returns>
    /// <remarks>Ask before reading, so that the answer never claims more than the rows hold.</remarks>
    Task<Result<DateTimeOffset?>> CheckAsync(CancellationToken cancellationToken);
}
