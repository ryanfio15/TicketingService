using System.Text.Json;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Common;
using Ticketing.Application.Partners;
using Ticketing.Contracts;
using Ticketing.Domain.Channels;
using Ticketing.Domain.Common;

namespace Ticketing.Application.Channels;

/// <summary>
/// Channel administration (spec section 8). Controllers map a request to one call here.
/// </summary>
/// <param name="channels">Channel persistence.</param>
/// <param name="partners">The Partners module, to check a partner before linking it.</param>
/// <param name="unitOfWork">Commit point.</param>
/// <param name="auditLog">Audit trail.</param>
/// <param name="tenantContext">The organization the caller acts for.</param>
public sealed class ChannelService(
    IChannelRepository channels,
    PartnerService partners,
    IUnitOfWork unitOfWork,
    IAuditLog auditLog,
    ITenantContext tenantContext)
{
    /// <summary>Creates a channel, suspended until it is explicitly activated.</summary>
    /// <param name="request">The requested channel.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The created channel, or a validation or conflict error.</returns>
    public async Task<Result<ChannelResponse>> CreateAsync(
        CreateChannelRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // A partner reseller does not inherit the whole catalogue by default, while a
        // first-party store does. Defaulting a partner to all-products would mean a channel
        // created for one promotion could sell everything the organization runs until somebody
        // noticed; defaulting a web store to listed-only would make it sell nothing, which at
        // least fails loudly, but for no good reason.
        var catalogMode = request.CatalogMode
            ?? (request.Type == ChannelType.Partner
                ? ChannelCatalogMode.ListedOnly
                : ChannelCatalogMode.AllProducts);

        // The organization comes from the token, never the request body (invariant 7).
        var channel = Channel.Create(
            tenantContext.OrganizationId,
            request.Name,
            request.Code,
            request.Type,
            request.PaymentMode,
            catalogMode,
            request.SalesWindowOffsetMinutes,
            request.MaxTicketsPerOrder,
            request.HoldMinutesOverride,
            request.RateLimitTier);

        if (channel.IsFailure)
        {
            return Result<ChannelResponse>.Failure(channel.Error);
        }

        // Checked after construction so a blank code reports CODE_REQUIRED rather than a
        // confusing uniqueness error about the empty string.
        if (await channels
            .CodeExistsAsync(channel.Value.Code, null, cancellationToken)
            .ConfigureAwait(false))
        {
            return Result<ChannelResponse>.Failure(ChannelErrors.CodeTaken);
        }

        channels.Add(channel.Value);

        auditLog.Record(
            nameof(Channel),
            channel.Value.Id.ToString(),
            "Created",
            after: Snapshot(channel.Value));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<ChannelResponse>.Success(ToResponse(channel.Value));
    }

    /// <summary>Reads one channel.</summary>
    /// <param name="id">The channel id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The channel, or <see cref="ChannelErrors.NotFound"/>.</returns>
    public async Task<Result<ChannelResponse>> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var channel = await channels.GetAsync(id, cancellationToken).ConfigureAwait(false);

        // Another organization's channel is reported as not found, not forbidden, so ids cannot
        // be probed (spec section 5).
        return channel is null
            ? Result<ChannelResponse>.Failure(ChannelErrors.NotFound)
            : Result<ChannelResponse>.Success(ToResponse(channel));
    }

    /// <summary>Reads a page of channels.</summary>
    /// <param name="cursor">Opaque cursor from a previous page, or null to start.</param>
    /// <param name="limit">Requested page size; clamped to the allowed range.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A page of channels, or a cursor error.</returns>
    public async Task<Result<Page<ChannelResponse>>> ListAsync(
        string? cursor,
        int? limit,
        CancellationToken cancellationToken)
    {
        var afterId = Cursor.Decode(cursor);
        if (afterId.IsFailure)
        {
            return Result<Page<ChannelResponse>>.Failure(afterId.Error);
        }

        var pageSize = PageLimits.Clamp(limit);

        // One extra row answers "is there another page" without a second COUNT query.
        var rows = await channels
            .ListAsync(afterId.Value, pageSize + 1, cancellationToken)
            .ConfigureAwait(false);

        var hasMore = rows.Count > pageSize;
        var items = (hasMore ? rows.Take(pageSize) : rows)
            .Select(ToResponse)
            .ToList();

        var nextCursor = hasMore && items.Count > 0
            ? Cursor.Encode(items[^1].Id)
            : null;

        return Result<Page<ChannelResponse>>.Success(new Page<ChannelResponse>(items, nextCursor));
    }

    /// <summary>Updates a channel's name and selling settings.</summary>
    /// <param name="id">The channel id.</param>
    /// <param name="request">The requested changes.</param>
    /// <param name="expectedRowVersion">Row version from the caller's <c>If-Match</c> header.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated channel, or a validation, concurrency or not-found error.</returns>
    public async Task<Result<ChannelResponse>> UpdateAsync(
        Guid id,
        UpdateChannelRequest request,
        byte[] expectedRowVersion,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(expectedRowVersion);

        var channel = await channels.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (channel is null)
        {
            return Result<ChannelResponse>.Failure(ChannelErrors.NotFound);
        }

        if (!channel.RowVersion.AsSpan().SequenceEqual(expectedRowVersion))
        {
            return Result<ChannelResponse>.Failure(ConcurrencyErrors.ETagStale);
        }

        var before = Snapshot(channel);

        var update = channel.Update(
            request.Name,
            request.PaymentMode,
            request.SalesWindowOffsetMinutes,
            request.MaxTicketsPerOrder,
            request.HoldMinutesOverride,
            request.RateLimitTier);

        if (update.IsFailure)
        {
            return Result<ChannelResponse>.Failure(update.Error);
        }

        auditLog.Record(nameof(Channel), channel.Id.ToString(), "Updated", before, Snapshot(channel));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<ChannelResponse>.Success(ToResponse(channel));
    }

    /// <summary>Replaces a channel's sellable catalogue.</summary>
    /// <param name="id">The channel id.</param>
    /// <param name="request">The catalogue to set.</param>
    /// <param name="expectedRowVersion">Row version from the caller's <c>If-Match</c> header.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated channel, or a validation, concurrency or not-found error.</returns>
    public async Task<Result<ChannelResponse>> SetCatalogAsync(
        Guid id,
        SetChannelCatalogRequest request,
        byte[] expectedRowVersion,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(expectedRowVersion);

        var channel = await channels.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (channel is null)
        {
            return Result<ChannelResponse>.Failure(ChannelErrors.NotFound);
        }

        if (!channel.RowVersion.AsSpan().SequenceEqual(expectedRowVersion))
        {
            return Result<ChannelResponse>.Failure(ConcurrencyErrors.ETagStale);
        }

        var productIds = request.ProductIds ?? [];

        // Refused here rather than discovered by a buyer: a catalogue naming a product that does
        // not exist leaves the channel configured and every basket refused.
        if (productIds.Count > 0)
        {
            var existing = await channels
                .ExistingProductIdsAsync(productIds, cancellationToken)
                .ConfigureAwait(false);

            if (productIds.Distinct().Any(productId => !existing.Contains(productId)))
            {
                return Result<ChannelResponse>.Failure(ChannelErrors.CatalogProductNotFound);
            }
        }

        var before = Snapshot(channel);

        var set = channel.SetCatalog(request.CatalogMode, productIds);
        if (set.IsFailure)
        {
            return Result<ChannelResponse>.Failure(set.Error);
        }

        auditLog.Record(
            nameof(Channel),
            channel.Id.ToString(),
            "CatalogChanged",
            before,
            Snapshot(channel));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<ChannelResponse>.Success(ToResponse(channel));
    }

    /// <summary>Links a channel to the partner that sells through it (spec section 12.6).</summary>
    /// <param name="id">The channel id.</param>
    /// <param name="request">The partner to link.</param>
    /// <param name="expectedRowVersion">Row version from the caller's <c>If-Match</c> header.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated channel, or a validation, conflict, concurrency or not-found error.</returns>
    /// <remarks>
    /// A wrong link can be corrected until it matters. Once the channel has orders, moving it would
    /// move them to somebody else's statement; once the partner has credentials, they carry this
    /// channel and would go on selling through it.
    /// </remarks>
    public async Task<Result<ChannelResponse>> SetPartnerAsync(
        Guid id,
        SetChannelPartnerRequest request,
        byte[] expectedRowVersion,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(expectedRowVersion);

        var channel = await channels.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (channel is null)
        {
            return Result<ChannelResponse>.Failure(ChannelErrors.NotFound);
        }

        if (!channel.RowVersion.AsSpan().SequenceEqual(expectedRowVersion))
        {
            return Result<ChannelResponse>.Failure(ConcurrencyErrors.ETagStale);
        }

        if (channel.PartnerId == request.PartnerId)
        {
            return Result<ChannelResponse>.Success(ToResponse(channel));
        }

        var before = Snapshot(channel);
        var previousPartnerId = channel.PartnerId;

        var assigned = channel.AssignToPartner(request.PartnerId);
        if (assigned.IsFailure)
        {
            return Result<ChannelResponse>.Failure(assigned.Error);
        }

        // Another organization's partner is not found, like any other id outside the tenant.
        var partner = await partners
            .GetAsync(request.PartnerId, cancellationToken)
            .ConfigureAwait(false);

        if (partner.IsFailure)
        {
            return Result<ChannelResponse>.Failure(partner.Error);
        }

        // A partner's token carries one channel, so it can only have one.
        if (await channels
            .PartnerHasOtherChannelAsync(request.PartnerId, id, cancellationToken)
            .ConfigureAwait(false))
        {
            return Result<ChannelResponse>.Failure(ChannelErrors.PartnerHasChannel);
        }

        if (previousPartnerId is { } previousId)
        {
            var previous = await partners.GetAsync(previousId, cancellationToken).ConfigureAwait(false);

            if ((previous.IsSuccess && previous.Value.ClientId is not null)
                || await channels.HasOrdersAsync(id, cancellationToken).ConfigureAwait(false))
            {
                return Result<ChannelResponse>.Failure(ChannelErrors.PartnerFixed);
            }
        }

        auditLog.Record(
            nameof(Channel),
            channel.Id.ToString(),
            "PartnerLinked",
            before,
            Snapshot(channel));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<ChannelResponse>.Success(ToResponse(channel));
    }

    /// <summary>Lets the channel open new carts (spec section 12.6, step 6).</summary>
    /// <param name="id">The channel id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The channel, or <see cref="ChannelErrors.NotFound"/>.</returns>
    /// <remarks>
    /// No <c>If-Match</c>: activation and suspension are deliberate single-field operations an
    /// operator reaches for in a hurry, and the outcome does not depend on what else changed.
    /// Requiring a fresh read first would mean a suspension racing a rename fails, which is the
    /// opposite of what an operator suspending a misbehaving reseller needs.
    /// </remarks>
    public Task<Result<ChannelResponse>> ActivateAsync(Guid id, CancellationToken cancellationToken) =>
        ChangeStatusAsync(id, activate: true, cancellationToken);

    /// <summary>Stops the channel opening new carts. Admissions already sold stay valid.</summary>
    /// <param name="id">The channel id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The channel, or <see cref="ChannelErrors.NotFound"/>.</returns>
    public Task<Result<ChannelResponse>> SuspendAsync(Guid id, CancellationToken cancellationToken) =>
        ChangeStatusAsync(id, activate: false, cancellationToken);

    private async Task<Result<ChannelResponse>> ChangeStatusAsync(
        Guid id,
        bool activate,
        CancellationToken cancellationToken)
    {
        var channel = await channels.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (channel is null)
        {
            return Result<ChannelResponse>.Failure(ChannelErrors.NotFound);
        }

        var before = Snapshot(channel);

        _ = activate ? channel.Activate() : channel.Suspend();

        // Suspending a channel stops a reseller selling; invariant 9 wants the actor on record.
        auditLog.Record(
            nameof(Channel),
            channel.Id.ToString(),
            activate ? "Activated" : "Suspended",
            before,
            Snapshot(channel));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<ChannelResponse>.Success(ToResponse(channel));
    }

    private static ChannelResponse ToResponse(Channel channel) => new(
        channel.Id,
        channel.Name,
        channel.Code,
        channel.Type,
        channel.Status,
        channel.PaymentMode,
        channel.CatalogMode,
        channel.Catalog.Select(entry => entry.ProductId).ToList(),
        channel.SalesWindowOffsetMinutes,
        channel.MaxTicketsPerOrder,
        channel.HoldMinutesOverride,
        channel.RateLimitTier,
        channel.PartnerId,
        ETag.Format(channel.RowVersion));

    private static string Snapshot(Channel channel) => JsonSerializer.Serialize(new
    {
        name = channel.Name,
        code = channel.Code,
        type = channel.Type.ToString(),
        status = channel.Status.ToString(),
        paymentMode = channel.PaymentMode.ToString(),
        catalogMode = channel.CatalogMode.ToString(),
        productIds = channel.Catalog.Select(entry => entry.ProductId).OrderBy(id => id).ToList(),
        salesWindowOffsetMinutes = channel.SalesWindowOffsetMinutes,
        maxTicketsPerOrder = channel.MaxTicketsPerOrder,
        holdMinutesOverride = channel.HoldMinutesOverride,
        rateLimitTier = channel.RateLimitTier,
        partnerId = channel.PartnerId,
    });
}
