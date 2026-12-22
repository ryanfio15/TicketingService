namespace Ticketing.Application.Abstractions;

/// <summary>
/// Encrypts and decrypts a secret this system has to be able to read back.
/// </summary>
/// <remarks>
/// For secrets that are <em>used</em> rather than merely verified. A client secret is only ever
/// checked against what a caller presented, so it is hashed and never recoverable. A webhook
/// signing secret has to compute an HMAC on every delivery, so it must come back out — hashing
/// it would make deliveries unsignable.
///
/// The master key is the one ADR 0008 already configures (<c>Signing:MasterKey</c>), so the
/// deployment has one key to manage rather than two, and a key vault replaces one thing.
/// <c>TicketSigner</c> still wraps signing keys with its own inline AES-GCM against separate
/// nonce and tag columns; that predates this port and is left alone deliberately, since changing
/// how issued keys are stored is not something to do in passing.
/// </remarks>
public interface ISecretProtector
{
    /// <summary>Encrypts a secret for storage.</summary>
    /// <param name="plaintext">The secret.</param>
    /// <returns>An opaque blob carrying everything needed to decrypt it.</returns>
    byte[] Protect(string plaintext);

    /// <summary>Decrypts a stored secret.</summary>
    /// <param name="ciphertext">A blob produced by <see cref="Protect"/>.</param>
    /// <returns>The secret.</returns>
    /// <exception cref="System.Security.Cryptography.CryptographicException">
    /// The blob was altered, truncated, or encrypted under a different master key. Thrown rather
    /// than returning null on purpose: a tampered secret must fail loudly, not sign deliveries
    /// with something unknown.
    /// </exception>
    string Unprotect(byte[] ciphertext);
}
