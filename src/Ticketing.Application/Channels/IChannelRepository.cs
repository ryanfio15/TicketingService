using Ticketing.Domain.Channels;

namespace Ticketing.Application.Channels;

/// <summary>
/// Persistence for the <see cref="Channel"/> aggregate.
/// </summary>
/// <remarks>
/// One interface per aggregate, not a generic repository (CLAUDE.md). Tenant scoping is not a
/// parameter: the implementation inherits it from the global query filter, so a caller cannot
/// ask for another organization's channels even by mistake.
/// </remarks>
public interface IChannelRepository
{
    /// <summary>Stages a new channel for insert.</summary>
    /// <param name="channel">The channel to add.</param>
    void Add(Channel channel);

    /// <summary>Loads a channel and its catalogue for modification.</summary>
    /// <param name="id">The channel id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The tracked channel, or null when it does not exist in this organization.</returns>
    Task<Channel?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Reads one page of channels, ordered by id.</summary>
    /// <param name="afterId">Exclusive lower bound from the cursor, or null to start.</param>
    /// <param name="limit">Maximum rows to return.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Up to <paramref name="limit"/> channels with their catalogues.</returns>
    Task<IReadOnlyList<Channel>> ListAsync(
        Guid? afterId,
        int limit,
        CancellationToken cancellationToken);

    /// <summary>Whether a channel with this code already exists in the organization.</summary>
    /// <param name="code">The candidate code, already upper-cased.</param>
    /// <param name="excludingId">A channel to ignore, when editing an existing one.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when the code is taken.</returns>
    Task<bool> CodeExistsAsync(
        string code,
        Guid? excludingId,
        CancellationToken cancellationToken);

    /// <summary>Which of the given product ids exist in the organization.</summary>
    /// <param name="productIds">Candidate products for a channel catalogue.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The subset that exists.</returns>
    /// <remarks>
    /// A catalogue entry naming a product that does not exist is silently unsellable: the channel
    /// would be configured, the operator satisfied, and every basket refused with a message about
    /// the catalogue rather than about the typo. Checked when the catalogue is set, where the
    /// operator can still act on it, rather than on the hot path of every cart item.
    /// </remarks>
    Task<IReadOnlyCollection<Guid>> ExistingProductIdsAsync(
        IReadOnlyCollection<Guid> productIds,
        CancellationToken cancellationToken);

    /// <summary>Whether a partner is linked to any channel other than this one.</summary>
    /// <param name="partnerId">The partner.</param>
    /// <param name="channelId">The channel to ignore.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when the partner already has another channel.</returns>
    Task<bool> PartnerHasOtherChannelAsync(
        Guid partnerId,
        Guid channelId,
        CancellationToken cancellationToken);

    /// <summary>Whether any order was ever placed through a channel.</summary>
    /// <param name="channelId">The channel.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when there is at least one order, paid or not.</returns>
    Task<bool> HasOrdersAsync(Guid channelId, CancellationToken cancellationToken);

    /// <summary>
    /// Reads a channel's selling policy for a caller confined to it, bypassing no filter.
    /// </summary>
    /// <param name="organizationId">The tenant the channel must belong to.</param>
    /// <param name="channelId">The channel from the caller's token.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The policy, or null when no such channel exists in that organization.</returns>
    /// <remarks>
    /// The organization is an explicit argument rather than ambient, for the reason ADR 0007
    /// records and M4 and M5 each relearned: the callers include paths with no tenant context,
    /// and a statement that binds <c>Guid.Empty</c> matches nothing while looking like a clean
    /// "not configured" answer. The guard stays in the query; only its source changes.
    /// </remarks>
    Task<ChannelPolicy?> FindPolicyAsync(
        Guid organizationId,
        Guid channelId,
        CancellationToken cancellationToken);
}
