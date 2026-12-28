using Ticketing.Domain.Common;

namespace Ticketing.Application.Tickets;

/// <summary>
/// Signs and verifies barcode payloads with an organization's key (ADR 0008).
/// </summary>
/// <remarks>
/// A port rather than a class so that the key material's home can change without touching
/// issuance or redemption. ADR 0008 keeps Phase 1's keys in the database wrapped under a
/// configured master key and names a KMS as the destination; this interface is the seam that
/// swap happens at.
/// </remarks>
public interface ITicketSigner
{
    /// <summary>Signs a payload with the organization's current key.</summary>
    /// <param name="organizationId">Whose key to sign with.</param>
    /// <param name="payload">What to sign.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The compact token a QR carries.</returns>
    /// <remarks>
    /// Generates the organization's first key on demand, so an organization provisioned before
    /// ADR 0008 needs no migration and onboarding gains no step.
    /// </remarks>
    Task<string> SignAsync(
        Guid organizationId,
        BarcodePayload payload,
        CancellationToken cancellationToken);

    /// <summary>Reads which ticket a token names, without checking its signature.</summary>
    /// <param name="token">The scanned token.</param>
    /// <returns>The claimed ticket id, or null when the token is not one of ours.</returns>
    /// <remarks>
    /// Only for finding the database to check the token in. A forged id leads to a database where
    /// <see cref="VerifyAsync"/> then refuses it.
    /// </remarks>
    Guid? ReadTicketId(string? token);

    /// <summary>Verifies a scanned token and returns what it claims.</summary>
    /// <param name="token">The scanned token.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// The payload when the signature verifies, or <see cref="TicketErrors.BarcodeInvalid"/>.
    /// </returns>
    /// <remarks>
    /// Takes no organization: a gate presents a token and nothing else, and which organization
    /// signed it is read from the key id inside the token. Verification therefore has to look
    /// across tenants, which is safe because a forged key id simply fails to verify — the
    /// signature, not the claim, is what grants anything (ADR 0007, ADR 0008).
    /// </remarks>
    Task<Result<BarcodePayload>> VerifyAsync(string? token, CancellationToken cancellationToken);
}
