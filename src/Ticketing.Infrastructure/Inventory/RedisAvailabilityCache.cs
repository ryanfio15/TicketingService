using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Inventory;

namespace Ticketing.Infrastructure.Inventory;

/// <summary>Redis implementation of <see cref="IAvailabilityCache"/>.</summary>
/// <param name="redis">The shared multiplexer, or an empty holder when Redis is not configured.</param>
/// <param name="options">Cache settings.</param>
/// <param name="tenantContext">The organization, which is part of every key.</param>
/// <param name="logger">Diagnostics.</param>
/// <remarks>
/// Every method swallows Redis faults and degrades to a cache miss. That is deliberate: this
/// cache sits in front of the browse path, and a Redis outage must slow the site down rather than
/// take it offline. The alternative — propagating the failure — converts a performance problem
/// into an availability one.
/// </remarks>
/// <summary>
/// Holds the multiplexer, or nothing when Redis is not configured.
/// </summary>
/// <param name="Multiplexer">The connection, or null.</param>
/// <remarks>
/// A wrapper rather than a nullable service registration, because the DI container's generic
/// constraints will not accept a nullable service type, and registering nothing would turn an
/// absent connection string into a resolution failure on the first availability read.
/// </remarks>
internal sealed record RedisConnection(IConnectionMultiplexer? Multiplexer);

internal sealed partial class RedisAvailabilityCache(
    RedisConnection redis,
    IOptions<AvailabilityCacheOptions> options,
    ITenantContext tenantContext,
    ILogger<RedisAvailabilityCache> logger) : IAvailabilityCache
{
    /// <inheritdoc />
    public async Task<AvailabilityResponse?> GetAsync(
        Guid slotId,
        CancellationToken cancellationToken)
    {
        if (redis.Multiplexer is null)
        {
            return null;
        }

        try
        {
            var value = await redis.Multiplexer.GetDatabase()
                .StringGetAsync(Key(slotId))
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);

            return value.IsNullOrEmpty
                ? null
                : JsonSerializer.Deserialize<AvailabilityResponse>(value.ToString());
        }
#pragma warning disable CA1031 // A cache fault must never fail the read it was speeding up.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            CacheUnavailable(logger, ex);

            return null;
        }
    }

    /// <inheritdoc />
    public async Task SetAsync(
        AvailabilityResponse availability,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(availability);

        if (redis.Multiplexer is null)
        {
            return;
        }

        try
        {
            await redis.Multiplexer.GetDatabase()
                .StringSetAsync(
                    Key(availability.SlotId),
                    JsonSerializer.Serialize(availability),
                    TimeSpan.FromMilliseconds(options.Value.TtlMilliseconds))
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        }
#pragma warning disable CA1031
        catch (Exception ex)
#pragma warning restore CA1031
        {
            CacheUnavailable(logger, ex);
        }
    }

    /// <inheritdoc />
    public async Task EvictAsync(Guid slotId, CancellationToken cancellationToken)
    {
        if (redis.Multiplexer is null)
        {
            return;
        }

        try
        {
            await redis.Multiplexer.GetDatabase()
                .KeyDeleteAsync(Key(slotId))
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        }
#pragma warning disable CA1031
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // A failed eviction is the one case with a visible consequence: the slot keeps
            // reporting its old count until the TTL lapses. Bounded to two seconds, which is why
            // the TTL exists at all rather than relying on eviction alone.
            CacheEvictionFailed(logger, slotId, ex);
        }
    }

    /// <summary>
    /// Builds the key. The organization is part of it, so one tenant can never read another's
    /// counts even if slot ids were ever guessable or reused.
    /// </summary>
    private RedisKey Key(Guid slotId) => string.Create(
        CultureInfo.InvariantCulture,
        $"availability:{tenantContext.OrganizationId}:{slotId}");

    [LoggerMessage(
        EventId = 2100,
        Level = LogLevel.Warning,
        Message = "Availability cache unavailable; falling back to a database read.")]
    private static partial void CacheUnavailable(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 2101,
        Level = LogLevel.Warning,
        Message = "Could not evict availability for slot {SlotId}; it stays stale until the TTL lapses.")]
    private static partial void CacheEvictionFailed(ILogger logger, Guid slotId, Exception exception);
}
