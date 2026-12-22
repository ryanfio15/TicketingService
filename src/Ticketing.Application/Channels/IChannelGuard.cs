using Ticketing.Domain.Common;

namespace Ticketing.Application.Channels;

/// <summary>
/// The channel rules the selling paths have to obey (spec section 8).
/// </summary>
/// <remarks>
/// A port rather than a direct call into <see cref="ChannelService"/>, because this is how one
/// module reaches another (CLAUDE.md): Orders asks Channels whether a sale is allowed, and gets
/// an answer, not an aggregate.
///
/// Every method takes the organization explicitly. ADR 0007's lesson, relearned twice since: the
/// callers include the reconciler and the provider webhook, which have no tenant context, and a
/// check that silently reads <c>Guid.Empty</c> answers "no such channel" — which on this path
/// would refuse every sale, or, worse, be special-cased into allowing them.
/// </remarks>
public interface IChannelGuard
{
    /// <summary>
    /// Resolves the channel a caller is confined to and verifies it may open a new cart.
    /// </summary>
    /// <param name="organizationId">The tenant the caller acts for.</param>
    /// <param name="channelId">The caller's <c>channel_id</c> claim, or null for staff.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// The policy, or null when the caller carries no channel claim; or
    /// <see cref="Domain.Channels.ChannelErrors.NotFound"/> when the claim names no channel in
    /// this organization, or <see cref="Domain.Channels.ChannelErrors.Suspended"/>.
    /// </returns>
    /// <remarks>
    /// A null policy for a staff caller is deliberate and is the gap recorded in
    /// <c>docs/progress.md</c>: staff tokens carry no <c>channel_id</c>, so a box-office sale is
    /// currently unchannelled. Refusing those callers here would stop the box office selling;
    /// inventing a channel for them would attribute sales to one nobody configured.
    /// </remarks>
    Task<Result<ChannelPolicy?>> ForNewCartAsync(
        Guid organizationId,
        Guid? channelId,
        CancellationToken cancellationToken);

    /// <summary>Resolves a channel's policy without checking its status.</summary>
    /// <param name="organizationId">The tenant the channel belongs to.</param>
    /// <param name="channelId">The channel id, or null for staff.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The policy, null for no channel claim, or a not-found error.</returns>
    /// <remarks>
    /// Separate from <see cref="ForNewCartAsync"/> because suspension stops *new* carts only
    /// (spec section 8). A buyer part-way through checkout on a channel suspended a second ago
    /// has inventory held and possibly money moving; refusing them would strand the hold and the
    /// payment to no benefit, since the units are already out of everyone else's reach.
    /// </remarks>
    Task<Result<ChannelPolicy?>> ResolveAsync(
        Guid organizationId,
        Guid? channelId,
        CancellationToken cancellationToken);

    /// <summary>Whether this channel may sell a given slot at all.</summary>
    /// <param name="policy">The channel's policy, or null for an unchannelled staff caller.</param>
    /// <param name="productId">The product the slot belongs to.</param>
    /// <param name="slotStartsAt">When the slot starts.</param>
    /// <param name="now">The current instant.</param>
    /// <returns>Success, or the first channel rule the slot breaks.</returns>
    /// <remarks>
    /// Checked where the slot is known, which is the hold path, and deliberately *before* the
    /// conditional hold statement: refusing afterwards would take the units and give them back,
    /// and under contention that denies someone else the last seat for the round trip (the same
    /// reason spec section 6 orders the sales-window check first).
    /// </remarks>
    Result MaySellSlot(
        ChannelPolicy? policy,
        Guid productId,
        DateTimeOffset slotStartsAt,
        DateTimeOffset now);

    /// <summary>Whether a basket of this size is within the channel's per-order cap.</summary>
    /// <param name="policy">The channel's policy, or null for an unchannelled staff caller.</param>
    /// <param name="quantityAfterAdd">Admissions the basket would hold once the line is added.</param>
    /// <returns>Success, or <see cref="Domain.Channels.ChannelErrors.OrderLimitExceeded"/>.</returns>
    /// <remarks>
    /// Separate from <see cref="MaySellSlot"/> because the cap is about the whole basket, which
    /// only the cart knows. Checking it on the hold path would compare the cap against one line
    /// and let a buyer past it with several.
    /// </remarks>
    Result WithinOrderLimit(ChannelPolicy? policy, int quantityAfterAdd);
}
