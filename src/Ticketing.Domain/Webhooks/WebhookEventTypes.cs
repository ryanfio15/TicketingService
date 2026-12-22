namespace Ticketing.Domain.Webhooks;

/// <summary>
/// The events a subscriber can receive (spec section 8).
/// </summary>
/// <remarks>
/// An allow list, not a filter over everything the outbox carries. The outbox is this system's
/// internal event log and holds things no partner should see or depend on; publishing it wholesale
/// would turn every internal event name into a public contract that cannot be changed afterwards.
/// A new outbound event is therefore a deliberate addition here.
/// </remarks>
public static class WebhookEventTypes
{
    /// <summary>An order was paid for and its admissions issued.</summary>
    public const string OrderConfirmed = "order.confirmed";

    /// <summary>Money was returned for one or more of an order's admissions.</summary>
    public const string OrderRefunded = "order.refunded";

    /// <summary>An admission was withdrawn without money moving.</summary>
    public const string TicketVoided = "ticket.voided";

    /// <summary>An admission was moved to another slot.</summary>
    public const string TicketExchanged = "ticket.exchanged";

    /// <summary>A slot's time or configuration changed.</summary>
    public const string SlotChanged = "slot.changed";

    /// <summary>A slot was called off.</summary>
    public const string SlotCancelled = "slot.cancelled";

    /// <summary>Every deliverable event type.</summary>
    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        OrderConfirmed,
        OrderRefunded,
        TicketVoided,
        TicketExchanged,
        SlotChanged,
        SlotCancelled,
    };

    /// <summary>Whether an outbox event type is one subscribers receive.</summary>
    /// <param name="type">The outbox row's type.</param>
    /// <returns>True when it should be fanned out.</returns>
    public static bool IsDeliverable(string? type) => type is not null && All.Contains(type);
}
