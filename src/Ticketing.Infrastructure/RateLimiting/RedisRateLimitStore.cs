using Microsoft.Extensions.Logging;
using StackExchange.Redis;
using Ticketing.Application.Abstractions;
using Ticketing.Infrastructure.Inventory;

namespace Ticketing.Infrastructure.RateLimiting;

/// <summary>
/// Rate-limit counters in Redis, so a client's limit holds across every API instance
/// (spec section 5).
/// </summary>
/// <remarks>
/// A fixed window per key, advanced by a single Lua script so the increment and the limit check
/// are one atomic step. Two instances cannot both see the last permit, which is the whole reason
/// the counters are not in process memory.
///
/// A fixed window rather than a sliding one, deliberately. A sliding window needs a sorted set
/// per client and a member per request, which is far more memory and more round-trip work on the
/// hot path, to buy a fairness property that matters at a boundary a client cannot observe. The
/// cost is the familiar one: a client can spend its whole allowance at the end of one window and
/// again at the start of the next. Spec section 5 puts volumetric defence at the reverse proxy,
/// so this limiter is about fairness between legitimate clients, and that burst does not break
/// it. The <c>redeem</c> policy's burst allowance exists for exactly this traffic shape anyway.
/// </remarks>
/// <param name="redis">The shared multiplexer, or an empty holder when Redis is not configured.</param>
/// <param name="logger">Diagnostics.</param>
internal sealed partial class RedisRateLimitStore(
    RedisConnection redis,
    ILogger<RedisRateLimitStore> logger) : IRateLimitStore
{
    /// <summary>
    /// Increments the window's counter and reports whether the permits fit.
    /// </summary>
    /// <remarks>
    /// Returns the count *after* the increment, plus the key's remaining time to live. The expiry
    /// is set only when the key is new, so a busy client cannot keep pushing its own window
    /// boundary forward and never reset.
    ///
    /// Over-count then refuse, rather than check then increment: a refused request still
    /// increments, which means a client hammering a spent window keeps it spent. That is the
    /// intended behaviour for a limiter and is why the script is written this way round.
    /// </remarks>
    private const string Script = """
        local count = redis.call('INCRBY', KEYS[1], ARGV[1])
        if count == tonumber(ARGV[1]) then
          redis.call('PEXPIRE', KEYS[1], ARGV[2])
        end
        local ttl = redis.call('PTTL', KEYS[1])
        return { count, ttl }
        """;

    /// <summary>Takes a place if one is free, first dropping any whose holder never came back.</summary>
    /// <remarks>Uses the Redis clock, because the instances' own clocks may disagree.</remarks>
    private const string EnterScript = """
        local time = redis.call('TIME')
        local now = time[1] * 1000 + math.floor(time[2] / 1000)
        redis.call('ZREMRANGEBYSCORE', KEYS[1], '-inf', now)
        local held = redis.call('ZCARD', KEYS[1])
        if held >= tonumber(ARGV[1]) then
          return { 0, held }
        end
        redis.call('ZADD', KEYS[1], now + ARGV[2], ARGV[3])
        redis.call('PEXPIRE', KEYS[1], ARGV[2])
        return { 1, held + 1 }
        """;

    /// <inheritdoc />
    public async Task<RateLimitDecision> TryEnterAsync(
        string key,
        Guid leaseId,
        int limit,
        TimeSpan maxHold,
        CancellationToken cancellationToken)
    {
        if (redis.Multiplexer is null)
        {
            return Allow(limit);
        }

        try
        {
            var result = await redis.Multiplexer.GetDatabase()
                .ScriptEvaluateAsync(
                    EnterScript,
                    [key],
                    [limit, (long)maxHold.TotalMilliseconds, leaseId.ToString("N")])
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);

            var values = (RedisValue[])result!;

            return new RateLimitDecision(
                (int)values[0] == 1,
                limit,
                Math.Max(0, limit - (int)values[1]),
                TimeSpan.Zero);
        }
#pragma warning disable CA1031 // A limiter fault must not become an outage on every endpoint.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LimiterUnavailable(logger, ex);

            return Allow(limit);
        }
    }

    /// <inheritdoc />
    public void Leave(string key, Guid leaseId)
    {
        try
        {
            redis.Multiplexer?.GetDatabase().SortedSetRemove(
                key, leaseId.ToString("N"), CommandFlags.FireAndForget);
        }
#pragma warning disable CA1031 // The request has already been answered, and the place frees itself.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LimiterUnavailable(logger, ex);
        }
    }

    /// <inheritdoc />
    public async Task<RateLimitDecision> TryAcquireAsync(
        string key,
        int permitLimit,
        TimeSpan window,
        int permits,
        CancellationToken cancellationToken)
    {
        if (redis.Multiplexer is null)
        {
            // No Redis configured. Allowing is the documented degradation; the in-process store
            // is registered instead when a host means to limit without Redis.
            return Allow(permitLimit);
        }

        try
        {
            var result = await redis.Multiplexer.GetDatabase()
                .ScriptEvaluateAsync(
                    Script,
                    [key],
                    [permits, (long)window.TotalMilliseconds])
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);

            var values = (RedisValue[])result!;
            var count = (long)values[0];
            var ttlMilliseconds = (long)values[1];

            // PTTL answers -1 for a key with no expiry and -2 for one that is gone. Either means
            // the window is not what this call thinks it is, so fall back to its full length
            // rather than reporting a negative retry-after.
            var retryAfter = ttlMilliseconds > 0
                ? TimeSpan.FromMilliseconds(ttlMilliseconds)
                : window;

            var allowed = count <= permitLimit;
            var remaining = (int)Math.Max(0, permitLimit - count);

            return new RateLimitDecision(
                allowed,
                permitLimit,
                remaining,
                allowed ? TimeSpan.Zero : retryAfter);
        }
#pragma warning disable CA1031 // A limiter fault must not become an outage on every endpoint.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LimiterUnavailable(logger, ex);

            return Allow(permitLimit);
        }
    }

    private static RateLimitDecision Allow(int permitLimit) =>
        new(Allowed: true, permitLimit, permitLimit, TimeSpan.Zero);

    [LoggerMessage(
        EventId = 6200,
        Level = LogLevel.Warning,
        Message = "Rate limit counters are unavailable; requests are being allowed through.")]
    private static partial void LimiterUnavailable(ILogger logger, Exception ex);
}
