namespace Ticketing.Application.Common;

/// <summary>
/// One page of a cursor-paginated list.
/// </summary>
/// <remarks>
/// Cursor pagination rather than offset (spec section 4): an offset re-scans every skipped row
/// and shifts under concurrent inserts, so page 2 can repeat or drop items. A cursor names the
/// last item seen, so the next page is a seek.
/// </remarks>
/// <typeparam name="T">The item type.</typeparam>
/// <param name="Items">The items on this page, at most the requested limit.</param>
/// <param name="NextCursor">
/// Cursor for the following page, or null when this is the last page. Opaque to clients: its
/// encoding is an implementation detail and may change within an API version.
/// </param>
public sealed record Page<T>(IReadOnlyList<T> Items, string? NextCursor);

/// <summary>Limits applied to every paginated endpoint.</summary>
public static class PageLimits
{
    /// <summary>Page size used when the caller does not ask for one.</summary>
    public const int Default = 50;

    /// <summary>Largest page a caller may request (spec section 4).</summary>
    public const int Max = 200;

    /// <summary>
    /// Clamps a requested limit into the allowed range.
    /// </summary>
    /// <param name="requested">The caller's requested limit, if any.</param>
    /// <returns>A limit between 1 and <see cref="Max"/>.</returns>
    public static int Clamp(int? requested) => requested switch
    {
        null or <= 0 => Default,
        > Max => Max,
        _ => requested.Value,
    };
}
