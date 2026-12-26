using Microsoft.Extensions.Options;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Inventory;

namespace Ticketing.Worker.Inventory;

/// <summary>
/// Returns lapsed holds' units to their pools (docs/design/phase1.md section 6).
/// </summary>
/// <param name="services">Scope factory, so each pass gets its own repository and connection.</param>
/// <param name="options">Sweep interval and batch size.</param>
/// <param name="timeProvider">The clock the sweep judges expiry against.</param>
/// <param name="jobLock">Keeps the job to one worker instance at a time.</param>
/// <param name="logger">Diagnostics.</param>
/// <remarks>
/// <para>
/// Without this, an abandoned basket withholds its units until someone intervenes. With it, the
/// units come back within one interval of lapsing.
/// </para>
/// <para>
/// The sweep is a safety net, not the enforcement. Checkout re-checks expiry in its own statement
/// (spec section 6), so a sweep that falls behind delays units returning but can never let an
/// expired hold convert. That ordering is what makes it safe to run this on a timer rather than
/// in the request path.
/// </para>
/// <para>
/// It runs with no tenant. Expiry is not anybody's request, so <c>ExpireHoldsAsync</c> is the one
/// repository method that omits the organization predicate, and the <c>(Status, ExpiresAt)</c>
/// index exists to serve exactly this query across all tenants.
/// </para>
/// </remarks>
internal sealed partial class HoldExpirySweep(
    IServiceScopeFactory services,
    IOptions<HoldExpiryOptions> options,
    TimeProvider timeProvider,
    IJobLock jobLock,
    ILogger<HoldExpirySweep> logger) : LockedJobService(jobLock, timeProvider)
{
    /// <inheritdoc />
    protected override TimeSpan Interval => TimeSpan.FromSeconds(options.Value.IntervalSeconds);

    /// <inheritdoc />
    protected override void OnStarted() =>
        SweepStarted(logger, options.Value.IntervalSeconds, options.Value.BatchSize);

    /// <inheritdoc />
    protected override void OnPassFailed(Exception exception) => SweepFailed(logger, exception);

    /// <inheritdoc />
    protected override async Task RunPassAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var total = 0;

        // Keep going while a pass fills its batch: a backlog from an outage would otherwise take
        // one interval per 500 holds to clear. The bound stops one tick from running forever if
        // holds are lapsing as fast as they are swept.
        for (var pass = 0; pass < settings.MaxPassesPerTick; pass++)
        {
            await using var scope = services.CreateAsyncScope();
            var inventory = scope.ServiceProvider.GetRequiredService<IInventoryRepository>();

            var expired = await inventory
                .ExpireHoldsAsync(Clock.GetUtcNow(), settings.BatchSize, cancellationToken)
                .ConfigureAwait(false);

            total += expired;

            if (expired < settings.BatchSize)
            {
                break;
            }
        }

        if (total > 0)
        {
            HoldsExpired(logger, total);
        }
    }

    [LoggerMessage(
        EventId = 1100,
        Level = LogLevel.Information,
        Message = "Hold expiry sweep started. Interval {IntervalSeconds}s, batch {BatchSize}.")]
    private static partial void SweepStarted(ILogger logger, int intervalSeconds, int batchSize);

    [LoggerMessage(
        EventId = 1101,
        Level = LogLevel.Information,
        Message = "Expired {Count} lapsed holds and returned their units.")]
    private static partial void HoldsExpired(ILogger logger, int count);

    [LoggerMessage(
        EventId = 1102,
        Level = LogLevel.Error,
        Message = "Hold expiry sweep failed. Units stay held until the next pass succeeds.")]
    private static partial void SweepFailed(ILogger logger, Exception exception);
}
