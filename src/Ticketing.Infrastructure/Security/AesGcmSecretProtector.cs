using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Ticketing.Application.Abstractions;
using Ticketing.Infrastructure.Tickets;

namespace Ticketing.Infrastructure.Security;

/// <summary>
/// AES-GCM protection for recoverable secrets, under the configured master key (ADR 0008).
/// </summary>
/// <param name="options">Signing options, which carry the master key.</param>
internal sealed class AesGcmSecretProtector(IOptions<SigningOptions> options) : ISecretProtector
{
    private const int NonceLength = 12;
    private const int TagLength = 16;

    /// <inheritdoc />
    public byte[] Protect(string plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);

        var bytes = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(NonceLength);
        var ciphertext = new byte[bytes.Length];
        var tag = new byte[TagLength];

        using var aes = new AesGcm(MasterKey(), TagLength);
        aes.Encrypt(nonce, bytes, ciphertext, tag);

        // Packed nonce || tag || ciphertext, so the stored value is one column and one lifetime.
        // Separate columns would let a partial update pair a new ciphertext with an old nonce,
        // which decrypts to nothing and looks like corruption.
        var packed = new byte[NonceLength + TagLength + ciphertext.Length];
        nonce.CopyTo(packed, 0);
        tag.CopyTo(packed, NonceLength);
        ciphertext.CopyTo(packed, NonceLength + TagLength);

        return packed;
    }

    /// <inheritdoc />
    public string Unprotect(byte[] ciphertext)
    {
        ArgumentNullException.ThrowIfNull(ciphertext);

        if (ciphertext.Length < NonceLength + TagLength)
        {
            throw new CryptographicException("The protected secret is truncated.");
        }

        var nonce = ciphertext.AsSpan(0, NonceLength);
        var tag = ciphertext.AsSpan(NonceLength, TagLength);
        var payload = ciphertext.AsSpan(NonceLength + TagLength);
        var plaintext = new byte[payload.Length];

        using var aes = new AesGcm(MasterKey(), TagLength);

        // Throws when the tag does not match, which is the point.
        aes.Decrypt(nonce, payload, tag, plaintext);

        return Encoding.UTF8.GetString(plaintext);
    }

    private byte[] MasterKey() =>
        // A 32-byte key derived from the configured secret. SHA-256 rather than a KDF because the
        // input is already a high-entropy secret from a secret store, not a password. Same
        // derivation as TicketSigner, so both read the same configured value.
        SHA256.HashData(Encoding.UTF8.GetBytes(options.Value.MasterKey));
}
