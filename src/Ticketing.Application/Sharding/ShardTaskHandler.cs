using System.Text.Json;
using Ticketing.Application.Inventory;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Sharding;

namespace Ticketing.Application.Sharding;

/// <summary>One order line to sell.</summary>
/// <param name="Id">The order line.</param>
/// <param name="SlotId">The slot sold.</param>
/// <param name="TicketTypeId">The ticket type sold.</param>
/// <param name="HoldId">The hold protecting the units.</param>
/// <param name="Quantity">How many.</param>
public sealed record SoldLine(Guid Id, Guid SlotId, Guid TicketTypeId, Guid HoldId, int Quantity);

/// <summary>A task as the event's database sees it.</summary>
/// <param name="Id">The task.</param>
/// <param name="OrganizationId">Owning tenant.</param>
/// <param name="OrderId">The order, in another database.</param>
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
/// Carries out a task on the event's own database (docs/design/phase2-scale-out.md section 7).
/// </summary>
/// <param name="tasks">Receipts.</param>
/// <param name="inventory">Converts and releases holds.</param>
/// <param name="ticketIssuer">Issues the admissions.</param>
/// <param name="timeProvider">The clock.</param>
/// <remarks>
/// The units, the tickets and the receipt commit together or not at all, so this can be stopped anywhere
/// and asked again.
/// </remarks>
public sealed class ShardTaskHandler(
    IShardTaskRepository tasks,
    IInventoryRepository inventory,
    TicketIssuer ticketIssuer,
    TimeProvider timeProvider)
{
    /// <summary>Carries out a task, or repeats the answer when it already was.</summary>
    /// <param name="request">The task.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The answer.</returns>
    public async Task<ShardTaskOutcome> HandleAsync(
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
                token => ConvertAllAsync(request, lines, token),
                cancellationToken)
            .ConfigureAwait(false);

        if (sold is not null)
        {
            return sold.Outcome;
        }

        // At least one hold is gone, so the whole event is refused and the rest goes back on sale.
        var refused = await tasks
            .CommitAsync(
                Receipt(request, ShardTaskOutcome.Refused),
                async token =>
                {
                    foreach (var line in lines)
                    {
                        await inventory
                            .ReleaseHoldInTransactionAsync(line.HoldId, request.OrganizationId, token)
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
        List<SoldLine> lines,
        CancellationToken cancellationToken)
    {
        foreach (var line in lines)
        {
            // Compared with the moment of payment, not with now: a buyer who paid in time keeps the
            // units even if this database was down for a while, unless the sweep already took them.
            if (!await inventory
                    .ConvertHoldInTransactionAsync(
                        line.HoldId, request.OrganizationId, request.CreatedAt, cancellationToken)
                    .ConfigureAwait(false))
            {
                return false;
            }
        }

        return true;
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
