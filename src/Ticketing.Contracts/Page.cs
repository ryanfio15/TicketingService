namespace Ticketing.Contracts;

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
