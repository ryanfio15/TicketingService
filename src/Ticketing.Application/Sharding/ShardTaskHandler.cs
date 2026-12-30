using System.Text.Json;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Application.Inventory;
using Ticketing.Application.Orders;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Inventory;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Sharding;
using Ticketing.Domain.Tickets;

namespace Ticketing.Application.Sharding;

/// <summary>A task as the database that is asked sees it.</summary>
/// <param name="Id">The task.</param>
/// <param name="OrganizationId">Owning tenant.</param>
/// <param name="OrderId">The order.</param>
/// <param name="Kind">What to do.</param>
/// <param name="Payload">What it needs to know, as JSON.</param>
/// <param name="CreatedAt">When it was created.</param>
public sealed record ShardTaskRequest(
    Guid Id,
    Guid OrganizationId,
    Guid OrderId,
    ShardTaskKind Kind,
    string Payload,
    DateTimeOffset CreatedAt);

/// <summary>
/// Carries out a task on the database it is meant for (docs/design/phase2-scale-out.md section 7).
/// </summary>
/// <param name="tasks">Receipts.</param>
/// <param name="inventory">Converts and releases holds.</param>
/// <param name="ticketIssuer">Issues the admissions.</param>
/// <param name="tickets">Tickets to take back.</param>
/// <param name="slots">Says whether a unit can still be sold again.</param>
/// <param name="orders">Orders to refund.</param>
/// <param name="cancelledEvents">Refunds them.</param>
/// <param name="timeProvider">The clock.</param>
/// <remarks>
/// The work and the receipt commit together or not at all, so this can be stopped anywhere
/// and asked again.
/// </remarks>
public sealed class ShardTaskHandler(
    IShardTaskRepository tasks,
    IInventoryRepository inventory,
    TicketIssuer ticketIssuer,
    ITicketRepository tickets,
    ISlotRepository slots,
    IOrderRepository orders,
    CancelledEventRefunds cancelledEvents,
    TimeProvider timeProvider)
{
    /// <summary>Carries out a task, or repeats the answer when it already was.</summary>
    /// <param name="request">The task.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The answer, or null when it is too early for one.</returns>
    public async Task<ShardTaskOutcome?> HandleAsync(
        ShardTaskRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var receipt = await tasks.FindReceiptAsync(request.Id, cancellationToken).ConfigureAwait(false);

        if (receipt is not null)
        {
            return receipt.Outcome;
        }

        return request.Kind switch
        {
            ShardTaskKind.Sell => await SellAsync(request, cancellationToken).ConfigureAwait(false),
            ShardTaskKind.TakeBack => await TakeBackAsync(request, cancellationToken).ConfigureAwait(false),
            ShardTaskKind.RefundCancelled =>
                await RefundCancelledAsync(request, cancellationToken).ConfigureAwait(false),
            ShardTaskKind.TakeUnits => await TakeUnitsAsync(request, cancellationToken).ConfigureAwait(false),
            ShardTaskKind.GiveUpTickets =>
                await GiveUpTicketsAsync(request, cancellationToken).ConfigureAwait(false),
            ShardTaskKind.IssueReplacements =>
                await IssueReplacementsAsync(request, cancellationToken).ConfigureAwait(false),
            ShardTaskKind.ReturnUnits =>
                await ReturnUnitsAsync(request, cancellationToken).ConfigureAwait(false),
            _ => throw new InvalidOperationException($"Unknown task kind '{request.Kind}'."),
        };
    }

    private async Task<ShardTaskOutcome> SellAsync(
        ShardTaskRequest request,
        CancellationToken cancellationToken)
    {
        // In one order everywhere, so that two sales of the same slots cannot block each other.
        var lines = JsonSerializer.Deserialize<List<SoldLine>>(request.Payload)!
            .OrderBy(line => line.SlotId)
            .ThenBy(line => line.HoldId)
            .ToList();
        var holds = lines.ConvertAll(line => line.HoldId);

        await ticketIssuer
            .IssueLinesAsync(
                request.OrganizationId,
                request.OrderId,
                lines,
                timeProvider.GetUtcNow(),
                cancellationToken)
            .ConfigureAwait(false);

        var sold = await tasks
            .CommitAsync(
                Receipt(request, ShardTaskOutcome.Done),
                token => ConvertAllAsync(request, holds, token),
                cancellationToken)
            .ConfigureAwait(false);

        // At least one hold is gone, so the whole event is refused and the rest goes back on sale.
        return sold?.Outcome ?? await RefuseSaleAsync(request, holds, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ShardTaskOutcome> RefuseSaleAsync(
        ShardTaskRequest request,
        IReadOnlyList<Guid> holdIds,
        CancellationToken cancellationToken)
    {
        var refused = await tasks
            .CommitAsync(
                Receipt(request, ShardTaskOutcome.Refused),
                async token =>
                {
                    foreach (var holdId in holdIds)
                    {
                        await inventory
                            .ReleaseHoldInTransactionAsync(holdId, request.OrganizationId, token)
                            .ConfigureAwait(false);
                    }

                    return true;
                },
                cancellationToken)
            .ConfigureAwait(false);

        return refused!.Outcome;
    }

    private async Task<bool> ConvertAllAsync(
        ShardTaskRequest request,
        IReadOnlyList<Guid> holdIds,
        CancellationToken cancellationToken)
    {
        foreach (var holdId in holdIds)
        {
            // Compared with the moment of payment, not with now: a buyer who paid in time keeps the
            // units even if this database was down for a while, unless the sweep already took them.
            if (await inventory
                    .ConvertHoldInTransactionAsync(
                        holdId, request.OrganizationId, request.CreatedAt, cancellationToken)
                    .ConfigureAwait(false))
            {
                continue;
            }

            // Sold already, and a hold is only ever for one order. That happens when the event was in the
            // order's own database, where the sale was not finished, and moved away since.
            var hold = await inventory
                .FindHoldAsync(holdId, request.OrganizationId, cancellationToken)
                .ConfigureAwait(false);

            if (hold is not { Status: HoldStatus.Converted })
            {
                return false;
            }
        }

        return true;
    }

    private async Task<ShardTaskOutcome> TakeBackAsync(
        ShardTaskRequest request,
        CancellationToken cancellationToken)
    {
        var asked = JsonSerializer.Deserialize<TakeBack>(request.Payload)!.Tickets;
        var ids = asked.Select(ticket => ticket.Id).ToHashSet();
        var now = timeProvider.GetUtcNow();

        var found = (await tickets
                .ListByOrderCrossTenantAsync(request.OrderId, cancellationToken)
                .ConfigureAwait(false))
            .Where(ticket => ids.Contains(ticket.Id))
            .ToList();

        // One was used, voided or exchanged since the refund was asked for. All of them stay as they are,
        // and none of them is paid back.
        if (found.Count != ids.Count
            || found.Exists(t => t.Status != TicketStatus.Issued || t.RedemptionCount > 0))
        {
            return await CommitAsync(request, ShardTaskOutcome.Refused, cancellationToken)
                .ConfigureAwait(false);
        }

        // A scan at this very moment makes the commit fail, and the next attempt sees it.
        found.ForEach(ticket => ticket.MarkRefunded(now));

        var receipt = await tasks
            .CommitAsync(
                Receipt(request, ShardTaskOutcome.Done),
                token => ReturnUnitsAsync(request.OrganizationId, asked, now, token),
                cancellationToken)
            .ConfigureAwait(false);

        return receipt!.Outcome;
    }

    private async Task<bool> ReturnUnitsAsync(
        Guid organizationId,
        IReadOnlyList<ReturnedTicket> returned,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        foreach (var units in returned.GroupBy(ticket => ticket.HoldId).OrderBy(units => units.Key))
        {
            var slot = await slots
                .GetCrossTenantAsync(units.First().SlotId, cancellationToken)
                .ConfigureAwait(false);

            if (slot is not null && slot.StartsAt > now)
            {
                await inventory
                    .ReturnSoldUnitsInTransactionAsync(
                        units.Key, organizationId, units.Count(), cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        return true;
    }

    private async Task<ShardTaskOutcome?> RefundCancelledAsync(
        ShardTaskRequest request,
        CancellationToken cancellationToken)
    {
        var order = await orders
            .GetCrossTenantAsync(request.OrderId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Order {request.OrderId} is not here.");

        if (order.Status == OrderStatus.PendingPayment)
        {
            // Paid, but another of its events has not answered yet. It can be refunded once it is confirmed.
            return null;
        }

        var voided = JsonSerializer.Deserialize<VoidedTickets>(request.Payload)!.Tickets;

        if (!voided.All(ticket => order.Lines.Any(line => line.Id == ticket.LineId)))
        {
            // Issued by an exchange that has not reached the order yet, so their price is not known here.
            return null;
        }

        var refund = cancelledEvents.Stage(order, voided);

        // Refused: there is nothing to give back.
        return await CommitAsync(
                request,
                refund is null ? ShardTaskOutcome.Refused : ShardTaskOutcome.Done,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>The new units are sold before anything is given up for them.</summary>
    private async Task<ShardTaskOutcome> TakeUnitsAsync(
        ShardTaskRequest request,
        CancellationToken cancellationToken)
    {
        Guid[] holds = [JsonSerializer.Deserialize<ReplacedTickets>(request.Payload)!.HoldId];

        var sold = await tasks
            .CommitAsync(
                Receipt(request, ShardTaskOutcome.Done),
                token => ConvertAllAsync(request, holds, token),
                cancellationToken)
            .ConfigureAwait(false);

        return sold?.Outcome ?? await RefuseSaleAsync(request, holds, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ShardTaskOutcome> GiveUpTicketsAsync(
        ShardTaskRequest request,
        CancellationToken cancellationToken)
    {
        var exchange = JsonSerializer.Deserialize<ReplacedTickets>(request.Payload)!;
        var ids = exchange.Tickets.Select(ticket => ticket.Id).ToHashSet();
        var now = timeProvider.GetUtcNow();

        var found = (await tickets
                .ListByOrderCrossTenantAsync(request.OrderId, cancellationToken)
                .ConfigureAwait(false))
            .Where(ticket => ids.Contains(ticket.Id))
            .ToList();

        // One was used, voided, refunded or exchanged since. All of them stay as they are.
        if (found.Count != ids.Count || found.Exists(ticket => ticket.CheckExchangeable().IsFailure))
        {
            return await CommitAsync(request, ShardTaskOutcome.Refused, cancellationToken)
                .ConfigureAwait(false);
        }

        // A scan at this very moment makes the commit fail, and the next attempt sees it.
        found.ForEach(ticket => ticket.MarkExchanged(now));

        var holds = exchange.Sold.ToDictionary(line => line.LineId, line => line.HoldId);

        var receipt = await tasks
            .CommitAsync(
                Receipt(request, ShardTaskOutcome.Done),
                async token =>
                {
                    foreach (var units in found.GroupBy(t => holds[t.OrderLineId]).OrderBy(units => units.Key))
                    {
                        await inventory
                            .ReturnSoldUnitsInTransactionAsync(
                                units.Key, request.OrganizationId, units.Count(), token)
                            .ConfigureAwait(false);
                    }

                    return true;
                },
                cancellationToken)
            .ConfigureAwait(false);

        return receipt!.Outcome;
    }

    private async Task<ShardTaskOutcome> IssueReplacementsAsync(
        ShardTaskRequest request,
        CancellationToken cancellationToken)
    {
        var exchange = JsonSerializer.Deserialize<ReplacedTickets>(request.Payload)!;

        await ticketIssuer
            .IssueLinesAsync(
                request.OrganizationId,
                request.OrderId,
                [new SoldLine(
                    exchange.Id,
                    exchange.SlotId,
                    exchange.TicketTypeId,
                    exchange.HoldId,
                    exchange.Quantity)],
                timeProvider.GetUtcNow(),
                cancellationToken,
                exchange.Tickets)
            .ConfigureAwait(false);

        return await CommitAsync(request, ShardTaskOutcome.Done, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ShardTaskOutcome> ReturnUnitsAsync(
        ShardTaskRequest request,
        CancellationToken cancellationToken)
    {
        var exchange = JsonSerializer.Deserialize<ReplacedTickets>(request.Payload)!;

        var receipt = await tasks
            .CommitAsync(
                Receipt(request, ShardTaskOutcome.Done),
                token => inventory.ReturnSoldUnitsInTransactionAsync(
                    exchange.HoldId, request.OrganizationId, exchange.Quantity, token),
                cancellationToken)
            .ConfigureAwait(false);

        return receipt?.Outcome
            ?? throw new InvalidOperationException(
                $"The units of exchange {exchange.ExchangeId} are not counted as sold.");
    }

    private async Task<ShardTaskOutcome> CommitAsync(
        ShardTaskRequest request,
        ShardTaskOutcome outcome,
        CancellationToken cancellationToken)
    {
        var receipt = await tasks
            .CommitAsync(Receipt(request, outcome), _ => Task.FromResult(true), cancellationToken)
            .ConfigureAwait(false);

        return receipt!.Outcome;
    }

    private ShardTaskReceipt Receipt(ShardTaskRequest request, ShardTaskOutcome outcome) =>
        ShardTaskReceipt.Create(
            request.Id,
            request.OrganizationId,
            request.OrderId,
            request.Kind,
            outcome,
            request.Payload,
            timeProvider.GetUtcNow()).Value;
}
