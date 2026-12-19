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

    /// <summary>Encodes a timestamp and id pair as a cursor.</summary>
    /// <param name="timestamp">The last item's ordering timestamp.</param>
    /// <param name="id">The last item's id, which breaks ties on equal timestamps.</param>
    /// <returns>An opaque cursor string.</returns>
    /// <remarks>
    /// For endpoints ordered by time rather than by id, such as a product's slots. The id is
    /// carried alongside so a page boundary that falls between two items sharing one timestamp
    /// neither repeats nor skips either of them.
    /// </remarks>
    public static string Encode(DateTimeOffset timestamp, Guid id)
    {
        var bytes = new byte[24];
        BitConverter.TryWriteBytes(bytes.AsSpan(0, 8), timestamp.UtcTicks);
        id.TryWriteBytes(bytes.AsSpan(8, 16));

        return Base64Url.EncodeToString(bytes);
    }

    /// <summary>Decodes a cursor back to a timestamp and id pair.</summary>
    /// <param name="cursor">The cursor supplied by the caller, if any.</param>
    /// <returns>
    /// The decoded pair, or a failure when the cursor is malformed. A null or empty cursor is
    /// not an error: it means "start at the beginning" and yields null.
    /// </returns>
    public static Result<(DateTimeOffset Timestamp, Guid Id)?> DecodeTimestamped(string? cursor)
    {
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return Result<(DateTimeOffset, Guid)?>.Success(null);
        }

        try
        {
            var bytes = Base64Url.DecodeFromChars(cursor);
            if (bytes.Length != 24)
            {
                return Result<(DateTimeOffset, Guid)?>.Failure(PaginationErrors.CursorInvalid);
            }

            var ticks = BitConverter.ToInt64(bytes, 0);
            if (ticks < 0 || ticks > DateTimeOffset.MaxValue.UtcTicks)
            {
                return Result<(DateTimeOffset, Guid)?>.Failure(PaginationErrors.CursorInvalid);
            }

            return Result<(DateTimeOffset, Guid)?>.Success((
                new DateTimeOffset(ticks, TimeSpan.Zero),
                new Guid(bytes.AsSpan(8, 16))));
        }
        catch (FormatException)
        {
            return Result<(DateTimeOffset, Guid)?>.Failure(PaginationErrors.CursorInvalid);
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
