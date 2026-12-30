using System.Text.Json;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Payments;
using Ticketing.Application.Sharding;
using Ticketing.Domain.Common;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Payments;
using Ticketing.Domain.Sharding;
using Ticketing.Domain.Tickets;

namespace Ticketing.Application.Orders;

/// <summary>
/// Applies exchanges whose order, old tickets and new slot are not all on one database
/// (docs/design/adr/0022).
/// </summary>
/// <param name="orders">Order persistence.</param>
/// <param name="exchanges">Exchange persistence.</param>
/// <param name="payments">Finds the top-up, when it has to go back.</param>
/// <param name="tasks">The step being carried out.</param>
/// <param name="router">Says what is on the current shard.</param>
/// <param name="sender">Asks the other databases.</param>
/// <param name="recorder">Records the outcome.</param>
/// <param name="settlement">Returns money.</param>
/// <param name="unitOfWork">Commit point.</param>
/// <param name="timeProvider">The clock.</param>
/// <remarks>
/// One step after another, so there is always exactly one open task: take the new units, take the old
/// tickets back, issue the new tickets. Only the first two can be refused. If the old tickets cannot be
/// taken back, the new units go back on sale; nobody had a ticket for them yet.
/// </remarks>
public sealed class SplitExchangeService(
    IOrderRepository orders,
    IExchangeRepository exchanges,
    IPaymentRepository payments,
    IShardTaskRepository tasks,
    IShardRouter router,
    ShardTaskSender sender,
    ExchangeRecorder recorder,
    RefundSettlement settlement,
    IUnitOfWork unitOfWork,
    TimeProvider timeProvider)
{
    /// <summary>
    /// Whether an exchange involves another database than the current one, or did when it began.
    /// </summary>
    /// <param name="exchange">The exchange. The current shard must be its order's.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when it cannot be applied in one transaction.</returns>
    public async Task<bool> IsSplitAsync(Exchange exchange, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(exchange);

        // A ticket's id is made beside its slot's.
        foreach (var id in exchange.Surrendered.Select(t => t.TicketId).Prepend(exchange.TargetSlotId))
        {
            if (!await router.IsHereAsync(id, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }

        // An event can move into this database between two steps, and the steps done stay done.
        var home = RoutedId.SliceOf(exchange.OrderId);
        var isOneEvent = RoutedId.SliceOf(exchange.TargetSlotId) == home
            && exchange.Surrendered.All(ticket => RoutedId.SliceOf(ticket.TicketId) == home);

        return !isOneEvent
            && await FindOpenAsync(exchange, cancellationToken).ConfigureAwait(false) is not null;
    }

    /// <summary>Stages the first step. The caller commits it with what made it possible.</summary>
    /// <param name="exchange">The exchange, whose money is settled.</param>
    /// <param name="order">Its order.</param>
    public void Begin(Exchange exchange, Order order)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        ArgumentNullException.ThrowIfNull(order);

        var payload = new ReplacedTickets(
            exchange.Id,
            RoutedId.CreateBeside(exchange.TargetSlotId),
            exchange.TargetSlotId,
            exchange.TargetTicketTypeId,
            exchange.HoldId,
            exchange.Quantity,
            [.. exchange.Surrendered.Select(t => new ReplacedTicket(
                t.TicketId, RoutedId.CreateBeside(exchange.TargetSlotId)))],
            [.. order.Lines.Select(line => new LineHold(line.Id, line.HoldId))]);

        Stage(exchange, ShardTaskKind.TakeUnits, payload);
    }

    /// <summary>Applies an exchange whose top-up was just paid.</summary>
    /// <param name="exchange">The exchange, not cancelled.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// True once the payment and the first step are saved, whoever finishes the rest; false when another
    /// process got there first.
    /// </returns>
    public async Task<Result<bool>> ApplyPaidAsync(Exchange exchange, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(exchange);

        var order = await orders
            .GetCrossTenantAsync(exchange.OrderId, cancellationToken)
            .ConfigureAwait(false);

        if (order is null)
        {
            return Result<bool>.Failure(OrderErrors.NotFound);
        }

        if (await FindOpenAsync(exchange, cancellationToken).ConfigureAwait(false) is null)
        {
            Begin(exchange, order);

            if (!await unitOfWork.TrySaveChangesAsync(cancellationToken).ConfigureAwait(false))
            {
                return Result<bool>.Success(false);
            }
        }

        await ContinueAsync(exchange, order, cancellationToken).ConfigureAwait(false);

        return Result<bool>.Success(true);
    }

    /// <summary>Continues every unfinished exchange of an order.</summary>
    /// <param name="order">The order.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    public async Task ContinueAllAsync(Order order, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(order);

        var unfinished = (await tasks.ListByOrderAsync(order.Id, cancellationToken).ConfigureAwait(false))
            .Where(IsOpenStep)
            .Select(task => Read(task).ExchangeId)
            .ToList();

        foreach (var id in unfinished)
        {
            if (await exchanges.GetCrossTenantAsync(id, cancellationToken).ConfigureAwait(false)
                is { } exchange)
            {
                await ContinueAsync(exchange, order, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Carries out the steps that are left.</summary>
    /// <param name="exchange">The exchange. Nothing may be staged.</param>
    /// <param name="order">Its order.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// The new tickets; why the exchange was called off; or <see cref="ExchangeErrors.InProgress"/> when
    /// the worker has to finish it.
    /// </returns>
    public async Task<Result<IReadOnlyList<Guid>>> ContinueAsync(
        Exchange exchange,
        Order order,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        ArgumentNullException.ThrowIfNull(order);

        while (true)
        {
            var step = await FindOpenAsync(exchange, cancellationToken).ConfigureAwait(false);

            if (step is null || !await sender.AskAsync([step], cancellationToken).ConfigureAwait(false))
            {
                return Result<IReadOnlyList<Guid>>.Failure(ExchangeErrors.InProgress);
            }

            var payload = Read(step);

            ShardTaskKind? next = (step.Kind, step.Outcome) switch
            {
                (ShardTaskKind.TakeUnits, ShardTaskOutcome.Done) => ShardTaskKind.GiveUpTickets,
                (ShardTaskKind.GiveUpTickets, ShardTaskOutcome.Done) => ShardTaskKind.IssueReplacements,
                (ShardTaskKind.GiveUpTickets, ShardTaskOutcome.Refused) => ShardTaskKind.ReturnUnits,
                _ => null,
            };

            if (next is null)
            {
                return step.Kind == ShardTaskKind.IssueReplacements
                    ? await FinishAsync(exchange, order, step, payload, cancellationToken)
                        .ConfigureAwait(false)
                    : await CallOffAsync(exchange, order, step, cancellationToken).ConfigureAwait(false);
            }

            step.Complete(timeProvider.GetUtcNow());
            Stage(exchange, next.Value, payload);

            if (!await unitOfWork.TrySaveChangesAsync(cancellationToken).ConfigureAwait(false))
            {
                // Another process is carrying it out.
                return Result<IReadOnlyList<Guid>>.Failure(ExchangeErrors.InProgress);
            }
        }
    }

    private async Task<Result<IReadOnlyList<Guid>>> FinishAsync(
        Exchange exchange,
        Order order,
        ShardTask step,
        ReplacedTickets payload,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var issued = payload.Tickets.Select(ticket => ticket.ReplacementId).ToList();
        var refund = recorder.Apply(exchange, order, payload.Id, issued, now);

        if (refund.IsFailure)
        {
            // The tickets have moved, so this is a bug. The task stays open and visible.
            throw new InvalidOperationException(
                $"Exchange {exchange.Id} was carried out but cannot be recorded: {refund.Error.Code}.");
        }

        step.Complete(now);

        if (!await unitOfWork.TrySaveChangesAsync(cancellationToken).ConfigureAwait(false))
        {
            return Result<IReadOnlyList<Guid>>.Failure(ExchangeErrors.InProgress);
        }

        // After the commit, like every refund: one the provider never heard of is found and sent again.
        if (refund.Value is { } owed)
        {
            await settlement.SettleAsync(owed, cancellationToken).ConfigureAwait(false);
        }

        return Result<IReadOnlyList<Guid>>.Success(issued);
    }

    /// <summary>The buyer keeps the old tickets, and gets back what they paid for the new ones.</summary>
    private async Task<Result<IReadOnlyList<Guid>>> CallOffAsync(
        Exchange exchange,
        Order order,
        ShardTask step,
        CancellationToken cancellationToken)
    {
        var why = step.Kind == ShardTaskKind.TakeUnits
            ? ExchangeErrors.TargetUnavailable
            : TicketErrors.NotExchangeable;
        var now = timeProvider.GetUtcNow();

        var topUp = await payments.GetTopUpAsync(exchange.Id, cancellationToken).ConfigureAwait(false);
        var cancelled = await recorder
            .CallOffAsync(exchange, order, topUp, why, cancellationToken)
            .ConfigureAwait(false);

        if (cancelled.IsFailure)
        {
            // Tried again until the provider takes it.
            step.Retry(cancelled.Error.Message, now);
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            return Result<IReadOnlyList<Guid>>.Failure(ExchangeErrors.InProgress);
        }

        step.Complete(now);

        return Result<IReadOnlyList<Guid>>.Failure(
            await unitOfWork.TrySaveChangesAsync(cancellationToken).ConfigureAwait(false)
                ? why
                : ExchangeErrors.InProgress);
    }

    private void Stage(Exchange exchange, ShardTaskKind kind, ReplacedTickets payload)
    {
        // Of two processes that get here at once, or one that gets here while the other gives the exchange
        // up, only one can commit.
        exchanges.MarkChanged(exchange);

        tasks.Add(ShardTask.Create(
            exchange.OrganizationId,
            exchange.OrderId,
            kind == ShardTaskKind.GiveUpTickets ? payload.Tickets[0].Id : exchange.TargetSlotId,
            kind,
            JsonSerializer.Serialize(payload),
            timeProvider.GetUtcNow(),
            ShardTaskSender.FirstRetryAfter).Value);
    }

    private async Task<ShardTask?> FindOpenAsync(Exchange exchange, CancellationToken cancellationToken) =>
        (await tasks.ListByOrderAsync(exchange.OrderId, cancellationToken).ConfigureAwait(false))
            .SingleOrDefault(task => IsOpenStep(task) && Read(task).ExchangeId == exchange.Id);

    /// <summary>Whether a task is a step of an exchange that is not finished.</summary>
    internal static bool IsOpenStep(ShardTask task) =>
        task.CompletedAt is null
        && task.Kind is ShardTaskKind.TakeUnits
            or ShardTaskKind.GiveUpTickets
            or ShardTaskKind.IssueReplacements
            or ShardTaskKind.ReturnUnits;

    private static ReplacedTickets Read(ShardTask task) =>
        JsonSerializer.Deserialize<ReplacedTickets>(task.Payload)!;
}
