namespace Ticketing.Application.Messaging;

/// <summary>What dispatching one batch did.</summary>
/// <param name="Dispatched">Events the broker confirmed.</param>
/// <param name="Rejected">Events the broker refused, each with an attempt counted.</param>
/// <param name="HasMore">True when another batch is probably waiting and is worth fetching now.</param>
/// <param name="Unavailable">Why the broker could not be used, or null when it answered.</param>
public sealed record OutboxDispatchBatch(
    int Dispatched,
    int Rejected,
    bool HasMore,
    string? Unavailable);
