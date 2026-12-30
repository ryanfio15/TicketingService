using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Ticketing.Domain.Auditing;
using Ticketing.Domain.Common;
using Ticketing.Domain.Messaging;
using Ticketing.Domain.Tickets;
using Ticketing.Domain.Webhooks;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>
/// Checks, inside the transaction of every save, that this shard owns the slices being changed.
/// </summary>
/// <param name="session">The scope's shard and slice.</param>
/// <remarks>
/// One per context, so it can remember what the save in progress changes. See <see cref="SliceGuard"/>.
/// </remarks>
internal sealed class SliceGuardInterceptor(ShardSession session)
    : DbCommandInterceptor, IDbTransactionInterceptor, ISaveChangesInterceptor
{
    private int[] _slices = [];

    private bool _isChecked;

    /// <inheritdoc />
    public ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);

        var context = eventData.Context!;
        _slices = StampAndList(context.ChangeTracker);
        _isChecked = false;

        // EF Core opens no transaction for a single statement, and the lock would be gone before that
        // statement runs.
        context.Database.AutoTransactionBehavior = _slices.Length > 0
            ? AutoTransactionBehavior.Always
            : AutoTransactionBehavior.WhenNeeded;

        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    /// <remarks>Everything here saves asynchronously. A synchronous save would not be checked.</remarks>
    public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) =>
        throw new NotSupportedException("Use SaveChangesAsync.");

    /// <inheritdoc />
    /// <remarks>Runs again when a transient error makes EF Core repeat the save.</remarks>
    public ValueTask<DbTransaction> TransactionStartedAsync(
        DbConnection connection,
        TransactionEndEventData eventData,
        DbTransaction result,
        CancellationToken cancellationToken = default)
    {
        _isChecked = false;

        return ValueTask.FromResult(result);
    }

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(eventData);

        // In front of the save's first statement instead of on its own: a trip to the database less, for
        // every save. The lock lasts until the transaction ends, so the first statement is enough.
        if (eventData.CommandSource == CommandSource.SaveChanges && _slices.Length > 0 && !_isChecked)
        {
            PutCheckInFront(command);
            _isChecked = true;
        }

        return ValueTask.FromResult(result);
    }

    private void PutCheckInFront(DbCommand command)
    {
        var names = new string[_slices.Length];

        for (var i = 0; i < _slices.Length; i++)
        {
            names[i] = string.Create(CultureInfo.InvariantCulture, $"@Slice{i}");

            var parameter = command.CreateParameter();
            parameter.ParameterName = names[i];
            parameter.Value = _slices[i];
            command.Parameters.Add(parameter);
        }

#pragma warning disable CA2100 // Only parameter names are put together here.
        command.CommandText = $"""
            IF EXISTS (
                SELECT 1 FROM (VALUES {string.Join(", ", names.Select(name => $"({name})"))}) w (SliceId)
                WHERE NOT EXISTS (
                    SELECT 1 FROM dbo.SliceOwnership o WITH (HOLDLOCK)
                    WHERE o.SliceId = w.SliceId AND o.State IN (N'Owned', N'Closing')))
                THROW 51001, N'The slice is moving to another shard.', 1;
            {command.CommandText}
            """;
#pragma warning restore CA2100
    }

    /// <summary>Fills in the slice of new rows whose id does not name it, and lists what to check.</summary>
    private int[] StampAndList(ChangeTracker tracker)
    {
        var slices = new SortedSet<int>();
        List<EntityEntry>? unnamed = null;

        foreach (var entry in tracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted))
            {
                continue;
            }

            if (SliceMap.FindById(entry) is { } slice)
            {
                slices.Add(slice);
            }
            else if (entry.State == EntityState.Added && SliceMap.ByColumn.Contains(entry.Metadata.ClrType))
            {
                (unnamed ??= []).Add(entry);
            }

            // Changing one that has no slice in its id is not checked. It would only mark a message as
            // sent, or a request as answered, and refusing cannot undo that. At worst the message is
            // sent again, which its receiver has to expect anyway.
        }

        if (unnamed is not null)
        {
            var beside = session.Slice ?? (slices.Count > 0 ? slices.Min : RoutedId.First);

            foreach (var entry in unnamed)
            {
                var slice = SliceOf(entry.Entity, tracker, beside);
                entry.Property(SliceMap.Column).CurrentValue = slice;
                slices.Add(slice);
            }
        }

        // It cannot move, so it needs no check.
        slices.Remove(RoutedId.First);

        return [.. slices];
    }

    private static int SliceOf(object row, ChangeTracker tracker, int beside) => row switch
    {
        AuditEntry audit => Guid.TryParse(audit.EntityId, out var id) ? RoutedId.SliceOf(id) : RoutedId.First,
        Redemption scan => scan.TicketId is { } ticket ? RoutedId.SliceOf(ticket) : RoutedId.First,
        WebhookDelivery delivery => tracker.Entries<OutboxMessage>()
            .FirstOrDefault(message => message.Entity.Id == delivery.OutboxMessageId)
            ?.Property<int>(SliceMap.Column).CurrentValue ?? RoutedId.First,
        _ => beside,
    };
}
