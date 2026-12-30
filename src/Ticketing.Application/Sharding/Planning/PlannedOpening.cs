namespace Ticketing.Application.Sharding.Planning;

/// <summary>The moment an event's sales open, and the rush that is expected then.</summary>
/// <param name="At">When, in UTC.</param>
/// <param name="OrdersPerSecond">How many orders per second.</param>
public sealed record PlannedOpening(DateTimeOffset At, double OrdersPerSecond);
