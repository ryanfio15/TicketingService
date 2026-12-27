namespace Ticketing.Domain.Messaging;

/// <summary>Which sales channels an event concerns, and so which partners may be told about it.</summary>
/// <param name="ChannelId">The channel that made the sale, or null.</param>
/// <param name="SlotId">The slot whose sellers are all concerned, or null.</param>
/// <remarks>
/// Partners in one organization are often competitors, so an event goes only to the partner whose
/// channel it concerns (CLAUDE.md invariant 7). The default value reaches nobody, so an event
/// queued without an audience is withheld rather than sent to everyone.
/// </remarks>
public readonly record struct EventAudience(Guid? ChannelId, Guid? SlotId)
{
    /// <summary>Whether no partner is concerned, as with a direct sale.</summary>
    public bool IsEmpty => ChannelId is null && SlotId is null;

    /// <summary>The channel that made a sale.</summary>
    /// <param name="channelId">The order's channel, or null for a direct sale.</param>
    /// <returns>That channel only.</returns>
    public static EventAudience Sale(Guid? channelId) => new(channelId, null);

    /// <summary>Every channel that has sold a slot.</summary>
    /// <param name="slotId">The slot.</param>
    /// <returns>The slot's sellers, worked out when the event is fanned out.</returns>
    public static EventAudience SellersOf(Guid slotId) => new(null, slotId);
}
