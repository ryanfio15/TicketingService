namespace Ticketing.Application.Messaging;

/// <summary>What the broker did with an event.</summary>
public enum PublishOutcome
{
    /// <summary>The broker confirmed it has taken responsibility for the event.</summary>
    Accepted = 1,

    /// <summary>
    /// The broker could not take any event just now: unreachable, overloaded or silent. Says
    /// nothing about this event, so it must not count against it.
    /// </summary>
    Unavailable = 2,

    /// <summary>The broker is working and refused this particular event.</summary>
    Rejected = 3,
}
