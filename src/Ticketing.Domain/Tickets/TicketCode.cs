using System.Security.Cryptography;
using Ticketing.Domain.Common;

namespace Ticketing.Domain.Tickets;

/// <summary>
/// A ticket's admission code: 128 random bits, Base32 encoded
/// (docs/design/phase1.md section 10).
/// </summary>
/// <remarks>
/// <para>
/// The code is the bearer credential for an admission, so it is generated from
/// <see cref="RandomNumberGenerator"/> and never derived from the ticket's id, a sequence, or
/// anything else a holder could see. Spec section 10 states that outright, because a guessable
/// code lets someone mint admissions for an event they never bought into.
/// </para>
/// <para>
/// Base32 rather than Base64 or hex: the alphabet has no lookalike characters, so a code can be
/// read aloud to support or typed off a printout without an O/0 or I/1 argument, and it survives
/// case folding — which matters because scanners and humans disagree about case.
/// </para>
/// </remarks>
/// <param name="Value">The encoded code, always upper case and <see cref="Length"/> long.</param>
public readonly record struct TicketCode(string Value)
{
    /// <summary>Characters in an encoded code.</summary>
    /// <remarks>
    /// 128 bits is 25.6 Base32 characters; the 26th carries the remaining two bits. Fixed width
    /// lets the unique index and the barcode payload both assume a size.
    /// </remarks>
    public const int Length = 26;

    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    private const int Bytes = 16;

    /// <summary>Generates a new code.</summary>
    /// <returns>A code built from 128 fresh random bits.</returns>
    public static TicketCode Create()
    {
        Span<byte> buffer = stackalloc byte[Bytes];
        RandomNumberGenerator.Fill(buffer);

        return new TicketCode(Encode(buffer));
    }

    /// <summary>Parses a scanned or typed code.</summary>
    /// <param name="candidate">Whatever the scanner or operator supplied.</param>
    /// <returns>The code, or <see cref="TicketErrors.CodeMalformed"/>.</returns>
    /// <remarks>
    /// Returns a failure rather than throwing: a gate posts whatever it read, and something that
    /// is not a code at all is an ordinary rejection to report, not a bug to crash on.
    /// </remarks>
    public static Result<TicketCode> From(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return Result<TicketCode>.Failure(TicketErrors.CodeMalformed);
        }

        var normalised = candidate.Trim().ToUpperInvariant();

        if (normalised.Length != Length)
        {
            return Result<TicketCode>.Failure(TicketErrors.CodeMalformed);
        }

        foreach (var character in normalised)
        {
            if (!Alphabet.Contains(character, StringComparison.Ordinal))
            {
                return Result<TicketCode>.Failure(TicketErrors.CodeMalformed);
            }
        }

        return Result<TicketCode>.Success(new TicketCode(normalised));
    }

    /// <inheritdoc />
    public override string ToString() => Value;

    private static string Encode(ReadOnlySpan<byte> source)
    {
        var encoded = new char[Length];

        var bitBuffer = 0;
        var bitCount = 0;
        var index = 0;

        foreach (var octet in source)
        {
            bitBuffer = (bitBuffer << 8) | octet;
            bitCount += 8;

            while (bitCount >= 5)
            {
                bitCount -= 5;
                encoded[index++] = Alphabet[(bitBuffer >> bitCount) & 31];
            }
        }

        if (bitCount > 0)
        {
            // The trailing bits are left-aligned into a final character rather than dropped, so
            // all 128 bits reach the code.
            encoded[index] = Alphabet[(bitBuffer << (5 - bitCount)) & 31];
        }

        return new string(encoded);
    }
}
