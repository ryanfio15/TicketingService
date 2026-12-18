using System.Buffers.Text;
using Ticketing.Domain.Common;

namespace Ticketing.Application.Common;

/// <summary>
/// Encodes and decodes the opaque pagination cursor.
/// </summary>
/// <remarks>
/// <para>
/// The cursor is the id of the last item on the previous page, base64url-encoded so it reads as
/// opaque and clients do not build their own. Encoding is not security: a caller who decodes it
/// learns only an id they were already shown, and tenant scoping still applies to the next
/// query.
/// </para>
/// <para>
/// Ordering is by <c>Id</c>. Note that SQL Server orders <c>uniqueidentifier</c> by its last six
/// bytes first, so this is *not* chronological even though the ids are UUIDv7 (ADR 0001).
/// Pagination only needs a total, stable order, which this is; endpoints that must return
/// results in time order sort explicitly on a timestamp column instead.
/// </para>
/// </remarks>
public static class Cursor
{
    /// <summary>Encodes an id as a cursor.</summary>
    /// <param name="id">The last id on the current page.</param>
    /// <returns>An opaque cursor string.</returns>
    public static string Encode(Guid id) => Base64Url.EncodeToString(id.ToByteArray());

    /// <summary>Decodes a cursor back to an id.</summary>
    /// <param name="cursor">The cursor supplied by the caller, if any.</param>
    /// <returns>
    /// The decoded id, or a failure when the cursor is malformed. A null or empty cursor is not
    /// an error: it means "start at the beginning" and yields null.
    /// </returns>
    public static Result<Guid?> Decode(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return Result<Guid?>.Success(null);
        }

        try
        {
            var bytes = Base64Url.DecodeFromChars(cursor);
            return bytes.Length == 16
                ? Result<Guid?>.Success(new Guid(bytes))
                : Result<Guid?>.Failure(PaginationErrors.CursorInvalid);
        }
        catch (FormatException)
        {
            return Result<Guid?>.Failure(PaginationErrors.CursorInvalid);
        }
    }
}

/// <summary>Error codes raised while paginating.</summary>
public static class PaginationErrors
{
    /// <summary>The cursor was not something this API issued.</summary>
    public static readonly Error CursorInvalid = new(
        "PAGINATION_CURSOR_INVALID",
        "The cursor is not valid. Use the nextCursor value from the previous page.");
}
