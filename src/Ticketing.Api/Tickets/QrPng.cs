using QRCoder;

namespace Ticketing.Api.Tickets;

/// <summary>Renders a signed barcode payload as a QR PNG (spec section 10).</summary>
/// <remarks>
/// Drawing only. Everything that decides whether a ticket is genuine happens in
/// <c>ITicketSigner</c> (ADR 0008), so this type holds no key material and a defect here can
/// produce an unreadable image but never a valid-looking forgery.
/// </remarks>
internal static class QrPng
{
    /// <summary>Pixels per QR module.</summary>
    /// <remarks>
    /// Twenty keeps a ~170-character payload readable from a phone screen at arm's length, which
    /// is the condition that actually matters at a gate, while staying a few kilobytes.
    /// </remarks>
    private const int PixelsPerModule = 20;

    /// <summary>Renders a token.</summary>
    /// <param name="token">The signed payload to encode.</param>
    /// <returns>PNG bytes.</returns>
    public static byte[] Render(string token)
    {
        using var generator = new QRCodeGenerator();

        // Q correction (25%) rather than L. A ticket is read off a cracked screen, a crumpled
        // printout, or through a scratched scanner window, and the payload is small enough that
        // the extra redundancy costs little.
        using var data = generator.CreateQrCode(token, QRCodeGenerator.ECCLevel.Q);
        using var png = new PngByteQRCode(data);

        return png.GetGraphic(PixelsPerModule);
    }
}
