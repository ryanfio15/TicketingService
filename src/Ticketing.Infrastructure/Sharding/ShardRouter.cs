using Dapper;
using Microsoft.Data.SqlClient;
using Ticketing.Application.Sharding;
using Ticketing.Domain.Common;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Sharding;

/// <inheritdoc />
/// <param name="catalog">The configured shards.</param>
/// <param name="directory">Where each slice is.</param>
/// <param name="session">The scope's current shard.</param>
/// <param name="context">The unit of work that would be left behind.</param>
internal sealed class ShardRouter(
    ShardCatalog catalog,
    ShardDirectory directory,
    ShardSession session,
    TicketingDbContext context) : IShardRouter
{
    /// <inheritdoc />
    public async Task RouteToAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!catalog.IsSharded)
        {
            return;
        }

        var shard = await directory
            .FindOwnerAsync(RoutedId.SliceOf(id), cancellationToken)
            .ConfigureAwait(false);

        // An id nobody issued has no slice. The control database answers that it does not exist.
        MoveTo(shard ?? catalog.Control, shard is null ? null : RoutedId.SliceOf(id));
    }

    /// <inheritdoc />
    public async Task<bool> RouteToHolderAsync(
        ShardRecord record,
        string key,
        CancellationToken cancellationToken)
    {
        if (!catalog.IsSharded)
        {
            return true;
        }

        var sql = record switch
        {
            ShardRecord.TicketCode => "SELECT COUNT(*) FROM Tickets WHERE Code = @Key;",
            ShardRecord.PaymentRef => "SELECT COUNT(*) FROM Payments WHERE ProviderRef = @Key;",
            ShardRecord.WebhookDelivery => "SELECT COUNT(*) FROM WebhookDeliveries WHERE Id = @Key;",
            ShardRecord.ReconciliationFinding =>
                "SELECT COUNT(*) FROM ReconciliationFindings WHERE Id = @Key;",
            _ => throw new ArgumentOutOfRangeException(nameof(record), record, null),
        };

        var found = await Task.WhenAll(catalog.All.Select(async shard =>
        {
            await using var connection = new SqlConnection(shard.ConnectionString);

            var count = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                sql, new { Key = key }, cancellationToken: cancellationToken)).ConfigureAwait(false);

            return count > 0 ? shard : null;
        })).ConfigureAwait(false);

        if (found.FirstOrDefault(shard => shard is not null) is not { } holder)
        {
            return false;
        }

        MoveTo(holder);

        return true;
    }

    /// <inheritdoc />
    public async Task<bool> IsHereAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!catalog.IsSharded)
        {
            return true;
        }

        var shard = await directory
            .FindAsync(RoutedId.SliceOf(id), cancellationToken)
            .ConfigureAwait(false);

        return (shard ?? catalog.Control) == session.Current;
    }

    /// <inheritdoc />
    public async Task<int> PlaceNewSliceAsync(CancellationToken cancellationToken)
    {
        var (slice, shard) = await directory.PlaceAsync(cancellationToken).ConfigureAwait(false);

        MoveTo(shard, slice);

        return slice;
    }

    private void MoveTo(Shard shard, int? slice = null)
    {
        if (shard == session.Current)
        {
            session.Use(shard, slice);

            return;
        }

        // The changes would be saved to the new shard, or fail there because the rows are elsewhere.
        if (context.ChangeTracker.HasChanges() || context.Database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException(
                $"Cannot move from shard '{session.Current}' to '{shard}' with unsaved changes.");
        }

        session.Use(shard, slice);
    }
}
