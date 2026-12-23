using Ticketing.Domain.Partners;

namespace Ticketing.Application.Partners;

/// <summary>
/// Persistence for the <see cref="Partner"/> aggregate.
/// </summary>
public interface IPartnerRepository
{
    /// <summary>Stages a new partner for insert.</summary>
    /// <param name="partner">The partner to add.</param>
    void Add(Partner partner);

    /// <summary>Loads a partner for modification.</summary>
    /// <param name="id">The partner id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The tracked partner, or null when it does not exist in this organization.</returns>
    Task<Partner?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Reads one page of partners, ordered by id.</summary>
    /// <param name="afterId">Exclusive lower bound from the cursor, or null to start.</param>
    /// <param name="limit">Maximum rows to return.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Up to <paramref name="limit"/> partners.</returns>
    Task<IReadOnlyList<Partner>> ListAsync(
        Guid? afterId,
        int limit,
        CancellationToken cancellationToken);

    /// <summary>The channel this partner sells through, or null when it has none yet.</summary>
    /// <param name="partnerId">The partner.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The channel id, or null.</returns>
    /// <remarks>
    /// Needed when minting credentials, because the <c>channel_id</c> claim is hardcoded onto the
    /// client. Read through the Channels module's own table rather than duplicated onto the
    /// partner: one of them would otherwise go stale, and a token carrying the stale one would
    /// sell against the wrong allotment.
    /// </remarks>
    Task<Guid?> FindChannelIdAsync(Guid partnerId, CancellationToken cancellationToken);

    /// <summary>
    /// Reads a partner's webhook endpoint and encrypted secret, across tenants.
    /// </summary>
    /// <param name="organizationId">The tenant the partner belongs to.</param>
    /// <param name="partnerId">The partner.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The subscription, or null when the partner has no webhook registered.</returns>
    /// <remarks>
    /// The organization is explicit because the caller is the worker dispatching deliveries,
    /// which has no ambient tenant (ADR 0007). The guard stays in the query.
    /// </remarks>
    Task<WebhookSubscription?> FindWebhookAsync(
        Guid organizationId,
        Guid partnerId,
        CancellationToken cancellationToken);
}

/// <summary>Where to deliver a partner's events, and what to sign them with.</summary>
/// <param name="PartnerId">The subscriber.</param>
/// <param name="Url">The absolute HTTPS endpoint.</param>
/// <param name="SecretCiphertext">The signing secret, still encrypted.</param>
public sealed record WebhookSubscription(
    Guid PartnerId,
    string Url,
    byte[] SecretCiphertext);
