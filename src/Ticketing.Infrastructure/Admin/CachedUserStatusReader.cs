using Microsoft.Extensions.Caching.Memory;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Admin;

namespace Ticketing.Infrastructure.Admin;

/// <summary>Remembers each user's status for up to a minute (spec section 13).</summary>
/// <param name="reader">Reads the status from the control database.</param>
/// <param name="cache">This instance's memory.</param>
/// <param name="tenant">The caller's organization.</param>
/// <param name="timeProvider">Clock for the minute.</param>
/// <remarks>
/// Every request of every shard needs this answer, and only the control database has it. Asking each
/// time made that one database the limit for all of them. In memory rather than in Redis, because a
/// Redis call per request would only move the shared limit.
///
/// The price: an instance that did not handle the disabling itself lets the user in for up to a minute
/// more.
/// </remarks>
internal sealed class CachedUserStatusReader(
    EfUserStatusReader reader,
    IMemoryCache cache,
    ITenantContext tenant,
    TimeProvider timeProvider) : IUserStatusReader
{
    private static readonly TimeSpan KeepFor = TimeSpan.FromSeconds(60);

    /// <inheritdoc />
    public async Task<UserAccessStatus> GetStatusAsync(
        string subject,
        CancellationToken cancellationToken)
    {
        var key = new Key(tenant.OrganizationId, subject);
        var now = timeProvider.GetUtcNow();

        if (cache.TryGetValue<Entry>(key, out var known) && known!.Until > now)
        {
            return known.Status;
        }

        var status = await reader.GetStatusAsync(subject, cancellationToken).ConfigureAwait(false);

        // Counted from before the read, so a status that changes meanwhile is not kept any longer.
        // The cache's own expiry only frees the memory.
        cache.Set(key, new Entry(status, now + KeepFor), KeepFor);

        return status;
    }

    /// <inheritdoc />
    public void Forget(string subject) => cache.Remove(new Key(tenant.OrganizationId, subject));

    private sealed record Key(Guid OrganizationId, string Subject);

    private sealed record Entry(UserAccessStatus Status, DateTimeOffset Until);
}
