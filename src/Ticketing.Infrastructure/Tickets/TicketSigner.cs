using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Common;
using Ticketing.Domain.Tickets;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Tickets;

/// <summary>
/// ECDSA P-256 signing over keys held in the database, wrapped under a configured master key
/// (ADR 0008).
/// </summary>
/// <param name="context">The unit of work for the current request or job.</param>
/// <param name="options">Signing configuration, including the master key.</param>
/// <param name="timeProvider">Clock, for key creation timestamps.</param>
internal sealed class TicketSigner(
    TicketingDbContext context,
    IOptions<SigningOptions> options,
    TimeProvider timeProvider) : ITicketSigner
{
    private const string Prefix = "T1";

    /// <inheritdoc />
    public async Task<string> SignAsync(
        Guid organizationId,
        BarcodePayload payload,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);

        var key = await GetOrCreateActiveKeyAsync(organizationId, cancellationToken)
            .ConfigureAwait(false);

        using var ecdsa = ECDsa.Create();
        ecdsa.ImportPkcs8PrivateKey(Unwrap(key), out _);

        var body = payload.ToBytes();
        var signature = ecdsa.SignData(body, HashAlgorithmName.SHA256);

        return string.Join('.', Prefix, key.KeyId, Base64Url(body), Base64Url(signature));
    }

    /// <inheritdoc />
    public Guid? ReadTicketId(string? token) =>
        TryParse(token, out _, out var body, out _)
        && BarcodePayload.FromBytes(body) is { IsSuccess: true } claimed
            ? claimed.Value.TicketId
            : null;

    /// <inheritdoc />
    public async Task<Result<BarcodePayload>> VerifyAsync(
        string? token,
        CancellationToken cancellationToken)
    {
        if (!TryParse(token, out var keyId, out var body, out var signature))
        {
            // A gate posts whatever it read off a screen. Something that is not one of our barcodes
            // is an ordinary rejection to report, not a fault to raise.
            return Result<BarcodePayload>.Failure(TicketErrors.BarcodeInvalid);
        }

        // Cross-tenant on purpose, and safe: the key id is only a hint about which public key to
        // try, and a forged one finds no key or fails the signature check. The signature is what
        // grants anything here, never the claim (ADR 0008).
        var key = await context.OrganizationSigningKeys
            .AsNoTracking()
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(k => k.KeyId == keyId, cancellationToken)
            .ConfigureAwait(false);

        if (key is null)
        {
            return Result<BarcodePayload>.Failure(TicketErrors.BarcodeInvalid);
        }

        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(key.PublicKey, out _);

        if (!ecdsa.VerifyData(body, signature, HashAlgorithmName.SHA256))
        {
            return Result<BarcodePayload>.Failure(TicketErrors.BarcodeInvalid);
        }

        return BarcodePayload.FromBytes(body);
    }

    private static bool TryParse(
        string? token,
        out string keyId,
        out byte[] body,
        out byte[] signature)
    {
        (keyId, body, signature) = (string.Empty, [], []);

        var parts = token?.Split('.') ?? [];

        if (parts.Length != 4 || !string.Equals(parts[0], Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            (keyId, body, signature) = (parts[1], FromBase64Url(parts[2]), FromBase64Url(parts[3]));

            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private async Task<OrganizationSigningKey> GetOrCreateActiveKeyAsync(
        Guid organizationId,
        CancellationToken cancellationToken)
    {
        var existing = await context.OrganizationSigningKeys
            .IgnoreQueryFilters()
            .Where(k => k.OrganizationId == organizationId && k.RetiredAt == null)
            .OrderByDescending(k => k.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (existing is not null)
        {
            return existing;
        }

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        var privateKey = ecdsa.ExportPkcs8PrivateKey();
        var publicKey = ecdsa.ExportSubjectPublicKeyInfo();

        var (wrapped, nonce, tag) = Wrap(privateKey);

        var created = OrganizationSigningKey.Create(
            organizationId,
            KeyId(),
            publicKey,
            wrapped,
            nonce,
            tag,
            timeProvider.GetUtcNow());

        if (created.IsFailure)
        {
            throw new InvalidOperationException(
                $"Could not create a signing key for {organizationId}: {created.Error.Code}.");
        }

        context.OrganizationSigningKeys.Add(created.Value);

        // Saved immediately rather than with the caller's unit of work. Issuance signs nothing,
        // so this only runs on a barcode read, and a key that exists in memory but was never
        // committed would sign tickets nothing can later verify.
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return created.Value;
    }

    private static string KeyId() =>
        Base64Url(RandomNumberGenerator.GetBytes(9));

    private byte[] Unwrap(OrganizationSigningKey key)
    {
        using var aes = new AesGcm(MasterKey(), AesGcm.TagByteSizes.MaxSize);

        var plaintext = new byte[key.PrivateKeyWrapped.Length];

        // Throws CryptographicException if the tag does not match, which is the point: a private
        // key altered in the database must fail loudly rather than sign with something unknown.
        aes.Decrypt(key.Nonce, key.PrivateKeyWrapped, key.Tag, plaintext);

        return plaintext;
    }

    private (byte[] Wrapped, byte[] Nonce, byte[] Tag) Wrap(byte[] privateKey)
    {
        var nonce = RandomNumberGenerator.GetBytes(AesGcm.NonceByteSizes.MaxSize);
        var wrapped = new byte[privateKey.Length];
        var tag = new byte[AesGcm.TagByteSizes.MaxSize];

        using var aes = new AesGcm(MasterKey(), AesGcm.TagByteSizes.MaxSize);
        aes.Encrypt(nonce, privateKey, wrapped, tag);

        return (wrapped, nonce, tag);
    }

    private byte[] MasterKey()
    {
        var configured = options.Value.MasterKey;

        // A 32-byte key derived from the configured secret. SHA-256 rather than a KDF because
        // the input is already a high-entropy secret from a secret store, not a password.
        return SHA256.HashData(Encoding.UTF8.GetBytes(configured));
    }

    private static string Base64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');

        return Convert.FromBase64String(padded.PadRight(
            padded.Length + ((4 - (padded.Length % 4)) % 4),
            '='));
    }
}
