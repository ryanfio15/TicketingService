using Microsoft.Extensions.Time.Testing;
using Ticketing.Application.Messaging;

namespace Ticketing.UnitTests.Messaging;

/// <summary>How long the dispatcher waits between tries during a broker outage.</summary>
[Trait("Category", "Unit")]
public sealed class BrokerBackoffTests
{
    private readonly FakeTimeProvider _clock = new();

    [Fact]
    public void RecordUnavailable_Repeatedly_WaitsLongerUpToThirtySeconds()
    {
        var backoff = new BrokerBackoff(_clock);

        foreach (var seconds in new[] { 2, 4, 8, 16, 30, 30, 30 })
        {
            backoff.RecordUnavailable();

            _clock.Advance(TimeSpan.FromSeconds(seconds) - TimeSpan.FromMilliseconds(1));
            backoff.CanTry.ShouldBeFalse($"it should still be waiting just before {seconds}s");

            _clock.Advance(TimeSpan.FromMilliseconds(1));
            backoff.CanTry.ShouldBeTrue($"it should try again after {seconds}s");
        }
    }

    [Fact]
    public void RecordUnavailable_ThroughAVeryLongOutage_StillRetriesEveryThirtySeconds()
    {
        var backoff = new BrokerBackoff(_clock);

        for (var i = 0; i < 10_000; i++)
        {
            backoff.RecordUnavailable();
        }

        _clock.Advance(TimeSpan.FromSeconds(30));
        backoff.CanTry.ShouldBeTrue();
    }

    [Fact]
    public void RecordAvailable_AfterAnOutage_StartsAgainFromTheShortestWait()
    {
        var backoff = new BrokerBackoff(_clock);
        backoff.RecordUnavailable();
        backoff.RecordUnavailable();
        backoff.RecordUnavailable();

        backoff.RecordAvailable();
        backoff.CanTry.ShouldBeTrue();

        backoff.RecordUnavailable();
        _clock.Advance(TimeSpan.FromSeconds(2));
        backoff.CanTry.ShouldBeTrue();
    }

    [Fact]
    public void Record_ReportsOnlyTheStartAndTheEndOfAnOutage()
    {
        // The job logs on these, so a long outage is two lines rather than thousands.
        var backoff = new BrokerBackoff(_clock);

        backoff.RecordAvailable().ShouldBeFalse("nothing was wrong");
        backoff.RecordUnavailable().ShouldBeTrue();
        backoff.RecordUnavailable().ShouldBeFalse();
        backoff.RecordAvailable().ShouldBeTrue();
        backoff.RecordAvailable().ShouldBeFalse();
    }
}
