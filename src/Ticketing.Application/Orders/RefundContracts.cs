using System.ComponentModel.DataAnnotations;
using Ticketing.Application.Common;
using Ticketing.Contracts;
using Ticketing.Domain.Orders;

namespace Ticketing.Application.Orders;

/// <summary>A request to refund specific tickets (docs/design/phase1.md section 11).</summary>
/// <param name="TicketIds">
/// Which admissions to refund. Whole tickets only: spec section 11 refunds tickets or a line,
/// never a part of one, because a partially refunded admission is not a thing a gate could
/// sensibly answer about.
/// </param>
/// <param name="Reason">Why, for the audit entry and the buyer. Required.</param>
public sealed record RefundRequest(
    IReadOnlyList<Guid>? TicketIds,
    [Required(AllowEmptyStrings = false)] string? Reason);

/// <summary>A refund as the API reports it.</summary>
/// <param name="Id">Identity. Also the provider's idempotency key.</param>
/// <param name="OrderId">The order refunded.</param>
/// <param name="Status">Where it is in its three steps.</param>
/// <param name="Amount">What went back to the buyer.</param>
/// <param name="Fee">What the product's policy kept.</param>
/// <param name="TicketIds">Which admissions it invalidated.</param>
/// <param name="Reason">Why it was issued.</param>
/// <param name="CreatedAt">When it was recorded, in UTC.</param>
/// <param name="SettledAt">When the provider settled it, in UTC.</param>
/// <param name="FailureReason">
/// Why the provider refused, when it did. The tickets stay invalid regardless: money is owed,
/// not tickets.
/// </param>
public sealed record RefundResponse(
    Guid Id,
    Guid OrderId,
    RefundStatus Status,
    MoneyDto Amount,
    MoneyDto Fee,
    IReadOnlyList<Guid> TicketIds,
    string Reason,
    DateTimeOffset CreatedAt,
    DateTimeOffset? SettledAt,
    string? FailureReason);
