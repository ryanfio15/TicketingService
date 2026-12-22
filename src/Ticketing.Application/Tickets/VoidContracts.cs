namespace Ticketing.Application.Tickets;

/// <summary>Why a ticket was voided (docs/design/phase1.md section 11).</summary>
/// <remarks>
/// A closed set rather than free text. Spec section 11 names three, and the reason drives
/// reporting: "how many complimentary tickets did we withdraw this season" is a question a
/// string field cannot answer, and a void with no reason is indistinguishable from a mistake.
/// </remarks>
public enum VoidReasonCode
{
    /// <summary>Sold or comped by error, and withdrawn before use.</summary>
    IssuedInError = 1,

    /// <summary>Withdrawn because the purchase was fraudulent.</summary>
    Fraud = 2,

    /// <summary>A complimentary admission taken back.</summary>
    ComplimentaryWithdrawn = 3,

    /// <summary>The slot itself was cancelled, so every ticket on it is void.</summary>
    /// <remarks>
    /// Set by the slot-cancellation job rather than a person, which is why it is separate: a
    /// report that lumped cancellations in with withdrawn comps would misread an operational
    /// decision as a commercial one.
    /// </remarks>
    SlotCancelled = 4,
}

/// <summary>A request to void one ticket.</summary>
/// <param name="ReasonCode">Why. Required, and one of the known codes.</param>
/// <param name="Notes">Anything a human needs to know, for the audit entry.</param>
/// <remarks>
/// <see cref="ReasonCode"/> is deliberately not <c>[Required]</c>. DataAnnotations would make a
/// missing code a <c>400</c> from model binding, and CLAUDE.md reserves 400 for a body that could
/// not be parsed at all; a well-formed request missing a required field is a <c>422</c>. The
/// service reports it, so the status matches the rest of the API.
/// </remarks>
public sealed record VoidTicketRequest(
    VoidReasonCode? ReasonCode,
    string? Notes);
