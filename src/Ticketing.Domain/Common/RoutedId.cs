using System.Buffers.Binary;

namespace Ticketing.Domain.Common;

/// <summary>
/// Ids that say which slice of the data they belong to (docs/design/phase2-scale-out.md section 4).
/// </summary>
/// <remarks>
/// <para>
/// A slice is the unit of data that lives on one shard: normally one product with its slots, stock,
/// orders and tickets. Most requests carry nothing but an id, so the id has to be enough to find the
/// right database. It names the slice and never the shard, because a slice can move and an id
/// printed on a ticket cannot.
/// </para>
/// <para>
/// The id is a UUID version 8: a version 7 id with its last 32 bits replaced by the slice number,
/// which leaves the 48-bit time and 42 random bits. Ids of the <see cref="First"/> slice stay version
/// 7, so every id created before slices existed already names the right one.
/// </para>
/// <para>
/// The slice number is not a permission. Anybody can type one, so it only decides where to look; the
/// organization and channel checks decide what the caller may see.
/// </para>
/// </remarks>
public static class RoutedId
{
    /// <summary>The slice holding everything created before slices existed.</summary>
    public const int First = 1;

    private const int ByteCount = 16;
    private const int VersionByte = 6;
    private const int SliceOffset = 12;
    private const byte SlicedVersion = 0x80;

    /// <summary>Creates a new id in a slice.</summary>
    /// <param name="slice">The slice number, at least <see cref="First"/>.</param>
    /// <returns>A time-ordered id that <see cref="SliceOf"/> maps back to the slice.</returns>
    public static Guid Create(int slice)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(slice, First);

        var id = Guid.CreateVersion7();

        if (slice == First)
        {
            return id;
        }

        Span<byte> bytes = stackalloc byte[ByteCount];
        id.TryWriteBytes(bytes, bigEndian: true, out _);

        bytes[VersionByte] = (byte)((bytes[VersionByte] & 0x0F) | SlicedVersion);
        BinaryPrimitives.WriteInt32BigEndian(bytes[SliceOffset..], slice);

        return new Guid(bytes, bigEndian: true);
    }

    /// <summary>Creates a new id in the same slice as an existing one.</summary>
    /// <param name="neighbour">The id to live beside, such as a slot's product.</param>
    /// <returns>A new id in the same slice.</returns>
    public static Guid CreateBeside(Guid neighbour) => Create(SliceOf(neighbour));

    /// <summary>Reads the slice an id belongs to.</summary>
    /// <param name="id">Any id, including one a client made up.</param>
    /// <returns>The slice number. An id that names none belongs to <see cref="First"/>.</returns>
    public static int SliceOf(Guid id)
    {
        Span<byte> bytes = stackalloc byte[ByteCount];
        id.TryWriteBytes(bytes, bigEndian: true, out _);

        if ((bytes[VersionByte] & 0xF0) != SlicedVersion)
        {
            return First;
        }

        return Math.Max(First, BinaryPrimitives.ReadInt32BigEndian(bytes[SliceOffset..]));
    }
}
