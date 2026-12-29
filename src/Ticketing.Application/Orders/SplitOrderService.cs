using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Messaging;
using Ticketing.Application.Sharding;
using Ticketing.Domain.Common;
using Ticketing.Domain.Messaging;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Sharding;

namespace Ticketing.Application.Orders;

/// <summary>
/// Finishes orders whose events are on more than one database (docs/design/phase2-scale-out.md
/// section 7).
/// </summary>
/// <param name="orders">Order persistence.</param>
/// <param name="payments">What was taken for the order.</param>
/// <param name="refunds">Refund persistence.</param>
/// <param name="tasks">What each event's database still has to do.</param>
/// <param name="router">Says whether an event is on the order's own shard.</param>
/// <param name="shards">Reaches the others.</param>
/// <param name="settlement">Returns the money for events that could not be sold.</param>
/// <param name="outbox">Events published after the commit that produced them.</param>
/// <param name="auditLog">Audit trail.</param>
/// <param name="unitOfWork">Commit point.</param>
/// <param name="timeProvider">The clock.</param>
/// <param name="logger">Diagnostics.</param>
/// <remarks>
/// <para>
/// Databases cannot share a transaction, so the sale is a list of tasks, one per event. They are saved
/// with the payment, each is carried out in one transaction on its event's database, and the order is
/// confirmed with the last answer. Every step can be repeated, so whoever comes next, a second webhook
/// or the worker, continues where the last one stopped.
/// </para>
/// <para>An order for events on one database never gets here.</para>
/// </remarks>
public sealed partial class SplitOrderService(
    IOrderRepository orders,
    IPaymentRepository payments,
    IRefundRepository refunds,
    IShardTaskRepository tasks,
    IShardRouter router,
    IShardRunner shards,
    RefundSettlement settlement,
    IOutbox outbox,
    IAuditLog auditLog,
    IUnitOfWork unitOfWork,
    TimeProvider timeProvider,
    ILogger<SplitOrderService> logger)
{
    private const string Actor = "split-order";

    /// <summary>How long the worker leaves an order to the request that is already finishing it.</summary>
    private static readonly TimeSpan FirstRetryAfter = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long to wait for one database. A payment provider gives up on a webhook after about as long,
    /// and the worker continues anyway.
    /// </summary>
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Whether any of an order's events is on another database.</summary>
    /// <param name="order">The order. The current shard must be its own.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when it cannot be finished in one transaction.</returns>
    public async Task<bool> IsSplitAsync(Order order, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(order);

        foreach (var line in order.Lines)
        {
            if (!await router.IsHereAsync(line.SlotId, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether an order's tasks have been saved, which happens when it is paid.</summary>
    /// <param name="order">The order.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when only <see cref="ContinueAsync(Order, CancellationToken)"/> is left.</returns>
    public async Task<bool> HasBegunAsync(Order order, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(order);

        var saved = await tasks.ListByOrderAsync(order.Id, cancellationToken).ConfigureAwait(false);

        return saved.Count > 0;
    }

    /// <summary>
    /// Stages one task per event. The caller commits them together with the payment.
    /// </summary>
    /// <param name="order">The paid order.</param>
    /// <param name="paidAt">When it was paid.</param>
    public void Begin(Order order, DateTimeOffset paidAt)
    {
        ArgumentNullException.ThrowIfNull(order);

        // Of two processes that see the payment at once, or one that sees it while the other expires the
        // order, only one can commit.
        orders.MarkChanged(order);

        foreach (var lines in order.Lines.GroupBy(line => RoutedId.SliceOf(line.SlotId)))
        {
            var payload = JsonSerializer.Serialize(lines
                .Select(l => new SoldLine(l.Id, l.SlotId, l.TicketTypeId, l.HoldId, l.Quantity)));

            tasks.Add(ShardTask.Create(
                order.OrganizationId,
                order.Id,
                lines.First().SlotId,
                ShardTaskKind.Sell,
                payload,
                paidAt,
                FirstRetryAfter).Value);
        }
    }

    /// <summary>Continues an order the worker found waiting.</summary>
    /// <param name="orderId">The order, on the current shard.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    public async Task ContinueAsync(Guid orderId, CancellationToken cancellationToken)
    {
        var order = await orders.GetCrossTenantAsync(orderId, cancellationToken).ConfigureAwait(false);

        if (order is not null)
        {
            await ContinueAsync(order, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Asks each event's database that has not answered, then finishes the order if all have.</summary>
    /// <param name="order">The order. Nothing may be staged.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <remarks>
    /// A database that cannot be reached leaves the order waiting for the worker. That is not an error of
    /// the caller's: the payment is already saved.
    /// </remarks>
    public async Task ContinueAsync(Order order, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(order);

        var open = (await tasks.ListByOrderAsync(order.Id, cancellationToken).ConfigureAwait(false))
            .Where(task => task.CompletedAt is null)
            .ToList();

        if (open.Count == 0)
        {
            return;
        }

        foreach (var task in open.Where(task => task.Outcome is null))
        {
            await AskAsync(task, cancellationToken).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        if (open.TrueForAll(task => task.Outcome is not null))
        {
            await FinishAsync(order, open, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task AskAsync(ShardTask task, CancellationToken cancellationToken)
    {
        var request = new ShardTaskRequest(
            task.Id, task.OrganizationId, task.OrderId, task.Kind, task.Payload, task.CreatedAt);

        using var limited = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limited.CancelAfter(AnswerTimeout);

        try
        {
            var outcome = await shards
                .RunNearAsync<ShardTaskHandler, ShardTaskOutcome>(
                    task.TargetId,
                    (handler, token) => handler.HandleAsync(request, token),
                    limited.Token)
                .ConfigureAwait(false);

            task.Answer(outcome);
        }
#pragma warning disable CA1031 // Whatever stopped this event must not stop the order's other events.
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            NoAnswer(logger, task.Id, task.OrderId, ex);
            task.Retry(ex.Message, timeProvider.GetUtcNow());
        }
    }

    private async Task FinishAsync(
        Order order,
        List<ShardTask> answered,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var lost = answered
            .Where(task => task.Outcome == ShardTaskOutcome.Refused)
            .SelectMany(task => JsonSerializer.Deserialize<List<SoldLine>>(task.Payload)!)
            .Select(line => line.Id)
            .ToHashSet();

        if (lost.Count == order.Lines.Count)
        {
            await FinishUnsoldAsync(order, answered, now, cancellationToken).ConfigureAwait(false);

            return;
        }

        var confirmed = order.Confirm(now);
        if (confirmed.IsFailure)
        {
            throw new InvalidOperationException(
                $"Order {order.Id} was sold but cannot be confirmed: {confirmed.Error.Code}.");
        }

        outbox.Queue(
            order.OrganizationId,
            "order.confirmed",
            OrderEvent(order),
            EventAudience.Sale(order.ChannelId));

        // What the buyer paid for the events that were gone goes back. The rest of the order stands.
        var refund = RefundLost(order, lost, now);

        var committed = await CommitAsync(answered, now, cancellationToken).ConfigureAwait(false);

        // After the commit, like every refund: one the provider never heard of is found and sent again.
        if (committed && refund is not null)
        {
            await settlement.SettleAsync(refund, cancellationToken).ConfigureAwait(false);
        }
    }

    private Refund? RefundLost(Order order, HashSet<Guid> lost, DateTimeOffset now)
    {
        var amount = order.Lines.Where(line => lost.Contains(line.Id)).Sum(line => line.LineTotal);

        if (amount == 0m)
        {
            return null;
        }

        var refund = Refund.Record(
            order.OrganizationId,
            order.Id,
            "Paid after the held tickets were gone.",
            amount,
            fee: 0m,
            order.Currency,
            Actor,
            now).Value;

        order.Refund(amount);
        refunds.Add(refund);

        var refunded = RefundService.RefundEvent(refund, order);

        outbox.Queue(
            order.OrganizationId, "order.refunded", refunded, EventAudience.Sale(order.ChannelId));

        auditLog.RecordFor(
            order.OrganizationId,
            Actor,
            nameof(Refund),
            refund.Id.ToString(),
            "Refunded",
            after: refunded);

        return refund;
    }

    /// <summary>Nothing could be sold, so the order ends like any other that was paid too late.</summary>
    private async Task FinishUnsoldAsync(
        Order order,
        List<ShardTask> answered,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var payment = await payments.GetByOrderAsync(order.Id, cancellationToken).ConfigureAwait(false);

        if (payment is null)
        {
            // A free order: there is nothing to give back.
            order.Expire();
            outbox.Queue(
                order.OrganizationId,
                "order.expired",
                OrderEvent(order),
                EventAudience.Sale(order.ChannelId));

            await CommitAsync(answered, now, cancellationToken).ConfigureAwait(false);

            return;
        }

        var returned = await settlement
            .ReturnUnusedAsync(
                payment,
                $"unavailable-{order.Id}",
                "Paid after the held tickets were gone.",
                cancellationToken)
            .ConfigureAwait(false);

        if (returned.IsFailure)
        {
            // Tried again until the provider takes it. A buyer charged for nothing is not a state to
            // walk away from.
            answered.ForEach(task => task.Retry(returned.Error.Message, now));
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            return;
        }

        order.MarkRefundedUnavailable();
        outbox.Queue(
            order.OrganizationId,
            "order.refunded_unavailable",
            OrderEvent(order),
            EventAudience.Sale(order.ChannelId));

        await CommitAsync(answered, now, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Commits the order's outcome, or answers false when another process already did.</summary>
    private async Task<bool> CommitAsync(
        List<ShardTask> answered,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        answered.ForEach(task => task.Complete(now));

        return await unitOfWork.TrySaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string OrderEvent(Order order) =>
        $$"""
        {"orderId":"{{order.Id}}","organizationId":"{{order.OrganizationId}}","total":{{order.Total.ToString(CultureInfo.InvariantCulture)}},"currency":"{{order.Currency}}","status":"{{order.Status}}"}
        """;

    [LoggerMessage(
        EventId = 1510,
        Level = LogLevel.Warning,
        Message = "No answer to task {TaskId} of order {OrderId}. The worker tries again.")]
    private static partial void NoAnswer(ILogger logger, Guid taskId, Guid orderId, Exception exception);
}
