using Ticketing.Application.Common;
using Ticketing.Contracts;
using Ticketing.Domain.Orders;

namespace Ticketing.Application.Orders;

/// <summary>A request to move admissions to another slot (docs/design/phase1.md section 11).</summary>
/// <param name="TicketIds">The admissions to give up. Whole tickets only.</param>
/// <param name="TargetSlotId">The slot to move to.</param>
/// <param name="TargetTicketTypeId">The admission category to move to.</param>
/// <param name="Reason">Why, for the audit entry.</param>
public sealed record ExchangeRequest(
    IReadOnlyList<Guid>? TicketIds,
    Guid TargetSlotId,
    Guid TargetTicketTypeId,
    string? Reason);

/// <summary>An exchange as the API reports it.</summary>
/// <param name="Id">Identity.</param>
/// <param name="OrderId">The order it belongs to.</param>
/// <param name="Status">Where it is in its life.</param>
/// <param name="SurrenderedTicketIds">The admissions given up, or about to be.</param>
/// <param name="IssuedTicketIds">The replacements, once it has been applied.</param>
/// <param name="TargetSlotId">The slot moved to.</param>
/// <param name="Quantity">How many admissions move.</param>
/// <param name="Difference">
/// What the buyer owes. Positive means payment is needed before this applies; negative means
/// money went back; zero means it applied immediately.
/// </param>
/// <param name="Fee">The product's exchange fee.</param>
/// <param name="ClientSecret">
/// The provider's client secret, when the buyer owes money. Null otherwise — an exchange that
/// costs nothing extra never involves the provider.
/// </param>
/// <param name="CreatedAt">When it was requested, in UTC.</param>
/// <param name="AppliedAt">When it was applied, in UTC.</param>
public sealed record ExchangeResponse(
    Guid Id,
    Guid OrderId,
    ExchangeStatus Status,
    IReadOnlyList<Guid> SurrenderedTicketIds,
    IReadOnlyList<Guid> IssuedTicketIds,
    Guid TargetSlotId,
    int Quantity,
    MoneyDto Difference,
    MoneyDto Fee,
    string? ClientSecret,
    DateTimeOffset CreatedAt,
    DateTimeOffset? AppliedAt);
