using Ticketing.Application.Abstractions;
using Ticketing.Application.Partners;
using Ticketing.Application.Sharding;
using Ticketing.Domain.Common;
using Ticketing.Domain.Partners;
using Ticketing.Domain.Webhooks;

namespace Ticketing.Application.Webhooks;

/// <summary>
/// Reading and replaying webhook deliveries (spec section 8).
/// </summary>
/// <remarks>
/// Spec section 8 asks for a dead-letter list "that admins can inspect and replay". Both halves
/// matter: a partner who was down for an afternoon has a list of events they never received, and
/// without a replay their only recourse is to reconcile by hand against the orders API.
/// </remarks>
/// <param name="deliveries">Delivery persistence.</param>
/// <param name="partners">Partner persistence, for the current endpoint on replay.</param>
/// <param name="router">Finds the database holding what is asked for.</param>
/// <param name="unitOfWork">Commit point.</param>
/// <param name="auditLog">Audit trail.</param>
/// <param name="tenantContext">The organization the caller acts for.</param>
/// <param name="timeProvider">The clock.</param>
public sealed class WebhookAdminService(
    IWebhookDeliveryRepository deliveries,
    IPartnerRepository partners,
    IShardRouter router,
    IUnitOfWork unitOfWork,
    IAuditLog auditLog,
    ITenantContext tenantContext,
    TimeProvider timeProvider)
{
    /// <summary>Most deliveries a single page returns.</summary>
    public const int MaxPageSize = 200;

    /// <summary>Lists a partner's deliveries, newest first.</summary>
    /// <param name="partnerId">The subscriber.</param>
    /// <param name="status">Only this status, or null for all.</param>
    /// <param name="limit">Page size, clamped to <see cref="MaxPageSize"/>.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The deliveries, or <see cref="PartnerErrors.NotFound"/>.</returns>
    public async Task<Result<IReadOnlyList<WebhookDeliveryResponse>>> ListAsync(
        Guid partnerId,
        WebhookDeliveryStatus? status,
        int? limit,
        CancellationToken cancellationToken)
    {
        // Confirms the partner is this organization's before reporting anything about it, so a
        // stranger's id cannot be probed through the delivery list.
        var partner = await partners.GetAsync(partnerId, cancellationToken).ConfigureAwait(false);
        if (partner is null)
        {
            return Result<IReadOnlyList<WebhookDeliveryResponse>>.Failure(PartnerErrors.NotFound);
        }

        var rows = await deliveries
            .ListForPartnerAsync(
                tenantContext.OrganizationId,
                partnerId,
                status,
                Math.Clamp(limit ?? 50, 1, MaxPageSize),
                cancellationToken)
            .ConfigureAwait(false);

        return Result<IReadOnlyList<WebhookDeliveryResponse>>.Success(
            rows.Select(ToResponse).ToList());
    }

    /// <summary>Puts a dead-lettered delivery back in the queue.</summary>
    /// <param name="partnerId">The subscriber.</param>
    /// <param name="deliveryId">The delivery to replay.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The requeued delivery, or an error.</returns>
    /// <remarks>
    /// The delivery is re-addressed to the partner's <em>current</em> endpoint rather than the one
    /// it was created with. That is the whole point of replaying after a failure: the usual reason
    /// a batch dead-lettered is that the endpoint was wrong, and re-sending to the same bad URL
    /// would just fail again.
    /// </remarks>
    public async Task<Result<WebhookDeliveryResponse>> ReplayAsync(
        Guid partnerId,
        Guid deliveryId,
        CancellationToken cancellationToken)
    {
        var partner = await partners.GetAsync(partnerId, cancellationToken).ConfigureAwait(false);
        if (partner is null)
        {
            return Result<WebhookDeliveryResponse>.Failure(PartnerErrors.NotFound);
        }

        if (partner.WebhookUrl is null)
        {
            return Result<WebhookDeliveryResponse>.Failure(PartnerErrors.WebhookNotRegistered);
        }

        // Deliveries are kept beside the event they report, and nothing in the request says where.
        await router
            .RouteToHolderAsync(ShardRecord.WebhookDelivery, deliveryId.ToString(), cancellationToken)
            .ConfigureAwait(false);

        var delivery = await deliveries
            .GetAsync(tenantContext.OrganizationId, deliveryId, cancellationToken)
            .ConfigureAwait(false);

        // Checked rather than assumed: the route names a partner and a delivery independently, so
        // one partner's id with another's delivery must not replay somebody else's event.
        if (delivery is null || delivery.PartnerId != partnerId)
        {
            return Result<WebhookDeliveryResponse>.Failure(WebhookErrors.NotFound);
        }

        var replayed = delivery.Replay(partner.WebhookUrl, timeProvider.GetUtcNow());
        if (replayed.IsFailure)
        {
            return Result<WebhookDeliveryResponse>.Failure(replayed.Error);
        }

        auditLog.Record(
            nameof(WebhookDelivery),
            delivery.Id.ToString(),
            "Replayed",
            after: System.Text.Json.JsonSerializer.Serialize(new
            {
                partnerId,
                eventType = delivery.EventType,
                url = delivery.Url,
            }));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<WebhookDeliveryResponse>.Success(ToResponse(delivery));
    }

    private static WebhookDeliveryResponse ToResponse(WebhookDelivery delivery) => new(
        delivery.Id,
        delivery.EventType,
        delivery.Status,
        delivery.AttemptCount,
        delivery.Url,
        delivery.CreatedAt,
        delivery.NextAttemptAt,
        delivery.DeliveredAt,
        delivery.LastError);
}

/// <summary>A webhook delivery as returned by the admin API.</summary>
/// <param name="Id">Identity, and the <c>X-Event-Id</c> the subscriber deduplicates on.</param>
/// <param name="EventType">What happened.</param>
/// <param name="Status">Where it is in its retry life.</param>
/// <param name="AttemptCount">How many attempts have been made.</param>
/// <param name="Url">Where it is addressed.</param>
/// <param name="CreatedAt">When it was created, or last replayed.</param>
/// <param name="NextAttemptAt">When the next attempt is due, or null if it is finished.</param>
/// <param name="DeliveredAt">When the subscriber accepted it, or null.</param>
/// <param name="LastError">Why the last attempt failed, if it did.</param>
/// <remarks>
/// Deliberately without the payload. A dead-letter list is read to find out what failed and why,
/// and including every body would make the common case — "show me this partner's failures" — both
/// slow and a way to read order data through an operational endpoint.
/// </remarks>
public sealed record WebhookDeliveryResponse(
    Guid Id,
    string EventType,
    WebhookDeliveryStatus Status,
    int AttemptCount,
    string Url,
    DateTimeOffset CreatedAt,
    DateTimeOffset? NextAttemptAt,
    DateTimeOffset? DeliveredAt,
    string? LastError);
