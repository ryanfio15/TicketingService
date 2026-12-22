using System.Buffers.Binary;
using Ticketing.Domain.Common;
using Ticketing.Domain.Tickets;

namespace Ticketing.Application.Tickets;

/// <summary>
/// What a QR carries: enough to verify a ticket with no network
/// (docs/design/phase1.md section 10).
/// </summary>
/// <param name="TicketId">Which ticket.</param>
/// <param name="SlotId">Which slot, so a scanner can reject another slot's ticket offline.</param>
/// <param name="ValidFrom">Start of the entry window, in UTC.</param>
/// <param name="ValidTo">End of the entry window, in UTC.</param>
/// <param name="Version">
/// Which issue this payload is for. A reissue moves the ticket's version on, so an older payload
/// stops matching and scans as superseded.
/// </param>
public sealed record BarcodePayload(
    Guid TicketId,
    Guid SlotId,
    DateTimeOffset ValidFrom,
    DateTimeOffset ValidTo,
    int Version)
{
    /// <summary>Bytes in the encoded body, before signing.</summary>
    /// <remarks>
    /// Two UUIDs, two Unix-second timestamps and a version. Fixed width so decoding needs no
    /// length prefixes and a truncated payload is rejected on size alone.
    /// </remarks>
    public const int ByteCount = 16 + 16 + 8 + 8 + 4;

    /// <summary>Renders the payload to its signable bytes.</summary>
    /// <returns>Exactly <see cref="ByteCount"/> bytes.</returns>
    /// <remarks>
    /// Deliberately a compact binary form rather than JSON. A QR's capacity is the constraint
    /// that matters at a gate: the bigger the payload, the denser the code, and a dense code is
    /// slower to read on a cracked phone screen in daylight.
    /// </remarks>
    public byte[] ToBytes()
    {
        var bytes = new byte[ByteCount];
        var span = bytes.AsSpan();

        TicketId.TryWriteBytes(span[..16]);
        SlotId.TryWriteBytes(span.Slice(16, 16));

        BinaryPrimitives.WriteInt64BigEndian(
            span.Slice(32, 8), ValidFrom.ToUnixTimeSeconds());

        BinaryPrimitives.WriteInt64BigEndian(
            span.Slice(40, 8), ValidTo.ToUnixTimeSeconds());

        BinaryPrimitives.WriteInt32BigEndian(span.Slice(48, 4), Version);

        return bytes;
    }

    /// <summary>Reads a payload back from its bytes.</summary>
    /// <param name="bytes">The decoded body.</param>
    /// <returns>The payload, or <see cref="TicketErrors.BarcodeInvalid"/>.</returns>
    public static Result<BarcodePayload> FromBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != ByteCount)
        {
            return Result<BarcodePayload>.Failure(TicketErrors.BarcodeInvalid);
        }

        return Result<BarcodePayload>.Success(new BarcodePayload(
            new Guid(bytes[..16]),
            new Guid(bytes.Slice(16, 16)),
            DateTimeOffset.FromUnixTimeSeconds(BinaryPrimitives.ReadInt64BigEndian(bytes.Slice(32, 8))),
            DateTimeOffset.FromUnixTimeSeconds(BinaryPrimitives.ReadInt64BigEndian(bytes.Slice(40, 8))),
            BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(48, 4))));
    }

    /// <summary>Builds the payload for a ticket.</summary>
    /// <param name="ticket">The ticket to describe.</param>
    /// <returns>Its payload.</returns>
    public static BarcodePayload For(Ticket ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);

        return new BarcodePayload(
            ticket.Id,
            ticket.SlotId,
            ticket.ValidFrom,
            ticket.ValidTo,
            ticket.Version);
    }
}
