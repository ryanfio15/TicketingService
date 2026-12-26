namespace Ticketing.Application.Messaging;

/// <summary>Decides when to try the broker again during an outage.</summary>
/// <param name="timeProvider">The clock.</param>
/// <remarks>
/// Waits 2, 4, 8 and 16 seconds, then 30 between tries. Capped low because the cost of a try is
/// one failed connection, while the cost of waiting is events arriving late after the broker is
/// back. Held in memory: a restarted worker simply tries at once.
/// </remarks>
public sealed class BrokerBackoff(TimeProvider timeProvider)
{
    private static readonly TimeSpan Maximum = TimeSpan.FromSeconds(30);

    private int _failures;
    private DateTimeOffset _retryAt = DateTimeOffset.MinValue;

    /// <summary>Whether enough time has passed to try the broker.</summary>
    public bool CanTry => timeProvider.GetUtcNow() >= _retryAt;

    /// <summary>Records that the broker could not be used.</summary>
    /// <returns>True when this starts an outage rather than continuing one.</returns>
    public bool RecordUnavailable()
    {
        _failures++;

        // The exponent is capped as well as the result, so a long outage cannot overflow it.
        var delay = TimeSpan.FromSeconds(Math.Pow(2, Math.Min(_failures, 10)));
        _retryAt = timeProvider.GetUtcNow() + (delay < Maximum ? delay : Maximum);

        return _failures == 1;
    }

    /// <summary>Records that the broker answered.</summary>
    /// <returns>True when this ends an outage.</returns>
    public bool RecordAvailable()
    {
        var wasUnavailable = _failures > 0;

        _failures = 0;
        _retryAt = DateTimeOffset.MinValue;

        return wasUnavailable;
    }
}
