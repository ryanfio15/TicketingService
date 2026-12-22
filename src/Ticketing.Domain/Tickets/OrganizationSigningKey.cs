using Ticketing.Domain.Common;

namespace Ticketing.Domain.Tickets;

/// <summary>
/// An organization's barcode signing key pair (ADR 0008, docs/design/phase1.md section 10).
/// </summary>
/// <remarks>
/// <para>
/// The private half is stored wrapped — AES-GCM under a master key that lives in configuration,
/// never in the database beside it. The public half is stored plainly because it is meant to be
/// handed to scanners; encrypting it would mean unwrapping on every manifest download to publish
/// something that is not a secret.
/// </para>
/// <para>
/// <see cref="KeyId"/> travels in every payload this key signs, so a scanner can pick the right
/// public key and a rotation does not invalidate tickets already in circulation. A retired key
/// stops signing but keeps verifying, which is what lets a ticket issued eighteen months ago
/// still scan.
/// </para>
/// </remarks>
public sealed class OrganizationSigningKey : Entity
{
    private OrganizationSigningKey(
        Guid id,
        Guid organizationId,
        string keyId,
        byte[] publicKey,
        byte[] privateKeyWrapped,
        byte[] nonce,
        byte[] tag,
        DateTimeOffset createdAt) : base(id)
    {
        OrganizationId = organizationId;
        KeyId = keyId;
        PublicKey = publicKey;
        PrivateKeyWrapped = privateKeyWrapped;
        Nonce = nonce;
        Tag = tag;
        CreatedAt = createdAt;
    }

    private OrganizationSigningKey()
    {
    }

    /// <summary>Owning tenant.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>
    /// Short identifier carried in the payload, so a verifier knows which key signed it.
    /// </summary>
    public string KeyId { get; private set; } = string.Empty;

    /// <summary>The public key, SPKI DER. Published to scanners.</summary>
    public byte[] PublicKey { get; private set; } = [];

    /// <summary>The private key, encrypted under the configured master key.</summary>
    public byte[] PrivateKeyWrapped { get; private set; } = [];

    /// <summary>The AES-GCM nonce used to wrap the private key. Unique per row.</summary>
    public byte[] Nonce { get; private set; } = [];

    /// <summary>The AES-GCM authentication tag, so tampering is detected on unwrap.</summary>
    public byte[] Tag { get; private set; } = [];

    /// <summary>When the key was created, in UTC.</summary>
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>When it stopped being used for signing, or null while it is current.</summary>
    public DateTimeOffset? RetiredAt { get; private set; }

    /// <summary>Whether this key may still sign new tickets.</summary>
    public bool IsActive => RetiredAt is null;

    /// <summary>Records a freshly generated key pair.</summary>
    /// <param name="organizationId">Owning tenant. Must not be empty.</param>
    /// <param name="keyId">Short identifier for the payload. Required.</param>
    /// <param name="publicKey">SPKI DER public key. Required.</param>
    /// <param name="privateKeyWrapped">The wrapped private key. Required.</param>
    /// <param name="nonce">The wrapping nonce. Required.</param>
    /// <param name="tag">The wrapping authentication tag. Required.</param>
    /// <param name="createdAt">When it was generated.</param>
    /// <returns>The key, or a validation error.</returns>
    public static Result<OrganizationSigningKey> Create(
        Guid organizationId,
        string keyId,
        byte[] publicKey,
        byte[] privateKeyWrapped,
        byte[] nonce,
        byte[] tag,
        DateTimeOffset createdAt)
    {
        if (organizationId == Guid.Empty)
        {
            return Result<OrganizationSigningKey>.Failure(TicketErrors.OrganizationRequired);
        }

        if (string.IsNullOrWhiteSpace(keyId)
            || publicKey is not { Length: > 0 }
            || privateKeyWrapped is not { Length: > 0 }
            || nonce is not { Length: > 0 }
            || tag is not { Length: > 0 })
        {
            return Result<OrganizationSigningKey>.Failure(TicketErrors.SigningKeyIncomplete);
        }

        return Result<OrganizationSigningKey>.Success(new OrganizationSigningKey(
            NewId(),
            organizationId,
            keyId,
            publicKey,
            privateKeyWrapped,
            nonce,
            tag,
            createdAt));
    }

    /// <summary>Stops this key signing new tickets, while it keeps verifying old ones.</summary>
    /// <param name="retiredAt">When it was retired.</param>
    /// <returns>Success, or a state error when it is already retired.</returns>
    public Result Retire(DateTimeOffset retiredAt)
    {
        if (RetiredAt is not null)
        {
            return Result.Success();
        }

        RetiredAt = retiredAt;

        return Result.Success();
    }
}
