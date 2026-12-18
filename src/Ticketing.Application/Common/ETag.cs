using System.Buffers.Text;
using Ticketing.Domain.Common;

namespace Ticketing.Application.Common;

/// <summary>
/// Translates between SQL Server's <c>rowversion</c> and the HTTP <c>ETag</c> header.
/// </summary>
/// <remarks>
/// Admin edits are guarded by <c>If-Match</c> (spec section 4) so two admins editing the same
/// venue cannot silently overwrite each other: the second write carries a stale token and is
/// rejected with 412 instead of winning by arriving last.
/// </remarks>
public static class ETag
{
    /// <summary>Formats a row version as a strong entity tag.</summary>
    /// <param name="rowVersion">The aggregate's row version.</param>
    /// <returns>A quoted entity tag, or an empty string when the row version is absent.</returns>
    public static string Format(byte[]? rowVersion) =>
        rowVersion is null or { Length: 0 }
            ? string.Empty
            : $"\"{Base64Url.EncodeToString(rowVersion)}\"";

    /// <summary>Parses an <c>If-Match</c> header value back to a row version.</summary>
    /// <param name="headerValue">The raw header value, with or without quotes.</param>
    /// <returns>
    /// The row version bytes, or a failure when the header is missing or unparseable. Missing
    /// and malformed are different errors because they map to different status codes: 428 asks
    /// the client to supply the header, 412 tells them theirs is stale.
    /// </returns>
    public static Result<byte[]> Parse(string? headerValue)
    {
        if (string.IsNullOrWhiteSpace(headerValue))
        {
            return Result<byte[]>.Failure(ConcurrencyErrors.IfMatchRequired);
        }

        var trimmed = headerValue.Trim();

        // Tolerate the weak validator prefix: a client echoing back what it was sent is the
        // normal case, but proxies have been known to add W/.
        if (trimmed.StartsWith("W/", StringComparison.Ordinal))
        {
            trimmed = trimmed[2..];
        }

        trimmed = trimmed.Trim('"');

        if (trimmed.Length == 0)
        {
            return Result<byte[]>.Failure(ConcurrencyErrors.IfMatchRequired);
        }

        try
        {
            return Result<byte[]>.Success(Base64Url.DecodeFromChars(trimmed));
        }
        catch (FormatException)
        {
            return Result<byte[]>.Failure(ConcurrencyErrors.ETagStale);
        }
    }
}

/// <summary>Error codes raised by optimistic concurrency checks.</summary>
public static class ConcurrencyErrors
{
    /// <summary>The caller omitted <c>If-Match</c> on an endpoint that requires it.</summary>
    public static readonly Error IfMatchRequired = new(
        "IF_MATCH_REQUIRED",
        "This endpoint requires an If-Match header carrying the ETag from a prior read.");

    /// <summary>The supplied token no longer matches the stored row.</summary>
    public static readonly Error ETagStale = new(
        "ETAG_STALE",
        "The resource changed since it was read. Re-read it and retry with the new ETag.");
}
