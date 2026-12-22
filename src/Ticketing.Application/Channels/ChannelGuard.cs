using Ticketing.Domain.Channels;
using Ticketing.Domain.Common;

namespace Ticketing.Application.Channels;

/// <summary>
/// Answers the selling paths' channel questions from the channel's stored configuration.
/// </summary>
/// <param name="channels">Channel persistence.</param>
public sealed class ChannelGuard(IChannelRepository channels) : IChannelGuard
{
    /// <inheritdoc />
    public async Task<Result<ChannelPolicy?>> ForNewCartAsync(
        Guid organizationId,
        Guid? channelId,
        CancellationToken cancellationToken)
    {
        var policy = await ResolveAsync(organizationId, channelId, cancellationToken)
            .ConfigureAwait(false);

        if (policy.IsFailure)
        {
            return policy;
        }

        // Suspending rejects new carts immediately (spec section 8).
        return policy.Value is { IsActive: false }
            ? Result<ChannelPolicy?>.Failure(ChannelErrors.Suspended)
            : policy;
    }

    /// <inheritdoc />
    public async Task<Result<ChannelPolicy?>> ResolveAsync(
        Guid organizationId,
        Guid? channelId,
        CancellationToken cancellationToken)
    {
        if (channelId is not { } id)
        {
            return Result<ChannelPolicy?>.Success(null);
        }

        var policy = await channels
            .FindPolicyAsync(organizationId, id, cancellationToken)
            .ConfigureAwait(false);

        // A token naming a channel that does not exist in this organization is not a 403: the
        // claim may name another tenant's channel, and saying so would confirm it exists.
        return policy is null
            ? Result<ChannelPolicy?>.Failure(ChannelErrors.NotFound)
            : Result<ChannelPolicy?>.Success(policy);
    }

    /// <inheritdoc />
    public Result MaySellSlot(
        ChannelPolicy? policy,
        Guid productId,
        DateTimeOffset slotStartsAt,
        DateTimeOffset now)
    {
        if (policy is null)
        {
            return Result.Success();
        }

        if (!policy.MaySell(productId))
        {
            return Result.Failure(ChannelErrors.ProductNotInCatalog);
        }

        // The channel's offset narrows the slot's own sales window and never widens it: the
        // slot's window is checked separately on the same path, so a channel cannot sell a slot
        // that is closed to everybody by configuring a negative offset -- which Channel.Create
        // refuses anyway.
        if (!policy.IsWithinSalesWindow(slotStartsAt, now))
        {
            return Result.Failure(ChannelErrors.SalesWindowClosed);
        }

        return Result.Success();
    }

    /// <inheritdoc />
    public Result WithinOrderLimit(ChannelPolicy? policy, int quantityAfterAdd) =>
        policy?.MaxTicketsPerOrder is { } cap && quantityAfterAdd > cap
            ? Result.Failure(ChannelErrors.OrderLimitExceeded)
            : Result.Success();
}
