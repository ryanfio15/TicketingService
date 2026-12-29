using Ticketing.Application.Sharding;
using Ticketing.Domain.Common;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Tickets;

namespace Ticketing.Application.Tickets;

/// <summary>Finds an order's tickets, wherever their events are.</summary>
/// <param name="tickets">Tickets on the current shard.</param>
/// <param name="router">Says whether an event is there.</param>
/// <param name="shards">Reaches the others.</param>
public sealed class OrderTickets(ITicketRepository tickets, IShardRouter router, IShardRunner shards)
{
    /// <summary>Lists an order's tickets, oldest first.</summary>
    /// <param name="order">The order. The current shard must be its own.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// The tickets. Those of events elsewhere are for reading only: they cannot be saved from here.
    /// </returns>
    public async Task<IReadOnlyList<Ticket>> ListAsync(Order order, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(order);

        var issued = await tickets.ListByOrderAsync(order.Id, cancellationToken).ConfigureAwait(false);
        var elsewhere = new List<Ticket>();

        foreach (var slotId in order.Lines
            .Select(line => line.SlotId)
            .DistinctBy(RoutedId.SliceOf))
        {
            if (!await router.IsHereAsync(slotId, cancellationToken).ConfigureAwait(false))
            {
                elsewhere.AddRange(await shards
                    .RunNearAsync<ITicketRepository, IReadOnlyList<Ticket>>(
                        slotId,
                        (there, token) => there.ListByOrderAsync(order.Id, token),
                        cancellationToken)
                    .ConfigureAwait(false));
            }
        }

        // Two of the events may share a database, which then answered for both.
        return elsewhere.Count == 0
            ? issued
            : [.. issued.Concat(elsewhere).DistinctBy(t => t.Id).OrderBy(t => t.IssuedAt).ThenBy(t => t.Id)];
    }
}
