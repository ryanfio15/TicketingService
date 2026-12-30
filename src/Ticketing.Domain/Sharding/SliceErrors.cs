using Ticketing.Domain.Common;

namespace Ticketing.Domain.Sharding;

/// <summary>Errors about where an event is kept.</summary>
public static class SliceErrors
{
    /// <summary>The event is between two databases for a few seconds.</summary>
    public static readonly Error Moving = new(
        "EVENT_MOVING",
        "The event is being moved to another database. Try again in a few seconds.");
}
