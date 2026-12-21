using Ticketing.Domain.Tickets;

namespace Ticketing.Application.Tickets;

/// <summary>One issued admission, as returned by the API.</summary>
/// <param name="Id">Identity.</param>
/// <param name="Code">
/// The admission code. Returned only to the buyer's own organization: it is the bearer
/// credential, so anyone holding it can be admitted.
/// </param>
/// <param name="Status">Where it is in its lifecycle.</param>
/// <param name="Version">
/// Which issue is current. A reissue moves this on, and the barcode already in circulation stops
/// verifying.
/// </param>
/// <param name="SlotId">The slot admitted to.</param>
/// <param name="TicketTypeId">The admission category.</param>
/// <param name="RedemptionCount">How many times it has been admitted.</param>
/// <param name="MaxRedemptions">How many times it may be admitted in total.</param>
/// <param name="ValidFrom">Start of the entry window, in UTC.</param>
/// <param name="ValidTo">End of the entry window, in UTC.</param>
/// <param name="IssuedAt">When it was issued, in UTC.</param>
/// <param name="ExchangedFromTicketId">The ticket this one replaced, if any.</param>
/// <param name="ETag">Concurrency token, required back in <c>If-Match</c> on changes.</param>
public sealed record TicketResponse(
    Guid Id,
    string Code,
    TicketStatus Status,
    int Version,
    Guid SlotId,
    Guid TicketTypeId,
    int RedemptionCount,
    int MaxRedemptions,
    DateTimeOffset ValidFrom,
    DateTimeOffset ValidTo,
    DateTimeOffset IssuedAt,
    Guid? ExchangedFromTicketId,
    string ETag);

/// <summary>Maps tickets onto their wire shape.</summary>
public static class TicketMapping
{
    /// <summary>Renders one ticket.</summary>
    /// <param name="ticket">The ticket.</param>
    /// <returns>Its wire representation.</returns>
    public static TicketResponse ToResponse(Ticket ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);

        return new TicketResponse(
            ticket.Id,
            ticket.Code,
            ticket.Status,
            ticket.Version,
            ticket.SlotId,
            ticket.TicketTypeId,
            ticket.RedemptionCount,
            ticket.MaxRedemptions,
            ticket.ValidFrom,
            ticket.ValidTo,
            ticket.IssuedAt,
            ticket.ExchangedFromTicketId,
            Convert.ToBase64String(ticket.RowVersion ?? []));
    }
}
