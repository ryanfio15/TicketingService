using System.Collections.Concurrent;
using Ticketing.Application.Abstractions;

namespace Ticketing.Infrastructure.RateLimiting;

/// <summary>
/// Rate-limit counters in this process's memory, for a host with no Redis and for tests.
/// </summary>
/// <remarks>
/// Honest about what it is: the limit holds <em>per instance</em>, so two instances behind a load
/// balancer allow twice the configured rate. That is why it is not the default anywhere that
/// runs more than one instance, and why spec section 5 puts the counters in Redis. It exists so a
/// single-instance deployment and the test suite can exercise the real limiter rather than
/// skipping it — a limiter that is switched off in tests is a limiter nobody has tested.
/// </remarks>
/// <param name="timeProvider">The clock, so a test can advance past a window boundary.</param>
internal sealed class InProcessRateLimitStore(TimeProvider timeProvider) : IRateLimitStore
{
    private readonly ConcurrentDictionary<string, Window> _windows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<Guid, DateTimeOffset>> _places = new(StringComparer.Ordinal);
    private readonly Lock _placesLock = new();

    /// <inheritdoc />
    public Task<RateLimitDecision> TryAcquireAsync(
        string key,
        int permitLimit,
        TimeSpan window,
        int permits,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();

        // AddOrUpdate runs its delegates under the bucket's lock, so the read, the expiry check
        // and the increment are one step for a given key. Doing it in three statements would let
        // two threads both see the last permit, which is the defect this type exists to avoid.
        var state = _windows.AddOrUpdate(
            key,
            _ => new Window(permits, now.Add(window)),
            (_, existing) => existing.ExpiresAt <= now
                ? new Window(permits, now.Add(window))
                : existing with { Count = existing.Count + permits });

        var allowed = state.Count <= permitLimit;
        var remaining = (int)Math.Max(0, permitLimit - state.Count);
        var retryAfter = state.ExpiresAt - now;

        return Task.FromResult(new RateLimitDecision(
            allowed,
            permitLimit,
            remaining,
            allowed || retryAfter < TimeSpan.Zero ? TimeSpan.Zero : retryAfter));
    }

    /// <inheritdoc />
    public Task<RateLimitDecision> TryEnterAsync(
        string key,
        Guid leaseId,
        int limit,
        TimeSpan maxHold,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();

        lock (_placesLock)
        {
            if (!_places.TryGetValue(key, out var held))
            {
                _places[key] = held = [];
            }

            foreach (var expired in held.Where(p => p.Value <= now).Select(p => p.Key).ToList())
            {
                held.Remove(expired);
            }

            var allowed = held.Count < limit;
            if (allowed)
            {
                held[leaseId] = now.Add(maxHold);
            }

            return Task.FromResult(new RateLimitDecision(
                allowed, limit, limit - held.Count, TimeSpan.Zero));
        }
    }

    /// <inheritdoc />
    public void Leave(string key, Guid leaseId)
    {
        lock (_placesLock)
        {
            if (_places.TryGetValue(key, out var held) && held.Remove(leaseId) && held.Count == 0)
            {
                _places.Remove(key);
            }
        }
    }

    private sealed record Window(long Count, DateTimeOffset ExpiresAt);
}
