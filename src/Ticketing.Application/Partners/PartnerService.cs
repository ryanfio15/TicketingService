using System.Security.Cryptography;
using System.Text.Json;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Common;
using Ticketing.Contracts;
using Ticketing.Domain.Common;
using Ticketing.Domain.Partners;

namespace Ticketing.Application.Partners;

/// <summary>
/// Partner onboarding (spec section 12.6). Controllers map a request to one call here.
/// </summary>
/// <param name="partners">Partner persistence.</param>
/// <param name="credentials">Credential provisioning at the identity provider.</param>
/// <param name="secrets">Encryption for the webhook signing secret.</param>
/// <param name="unitOfWork">Commit point.</param>
/// <param name="auditLog">Audit trail.</param>
/// <param name="tenantContext">The organization the caller acts for.</param>
/// <param name="timeProvider">The clock.</param>
public sealed class PartnerService(
    IPartnerRepository partners,
    IPartnerCredentialProvisioner credentials,
    ISecretProtector secrets,
    IUnitOfWork unitOfWork,
    IAuditLog auditLog,
    ITenantContext tenantContext,
    TimeProvider timeProvider)
{
    /// <summary>Shortest webhook secret accepted from a caller.</summary>
    /// <remarks>
    /// The signature is all a receiver has to tell a real delivery from a forged one, so a short
    /// secret is worse than none: it looks like protection while being guessable.
    /// </remarks>
    public const int MinimumWebhookSecretLength = 32;

    /// <summary>Creates a partner, in <see cref="PartnerStatus.Onboarding"/>.</summary>
    /// <param name="request">The partner to create.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The created partner, or a validation error.</returns>
    public async Task<Result<PartnerResponse>> CreateAsync(
        CreatePartnerRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var partner = Partner.Create(
            tenantContext.OrganizationId,
            request.LegalName,
            request.ContactEmail,
            request.ContactPhone,
            request.PaymentMode,
            request.RatePercent);

        if (partner.IsFailure)
        {
            return Result<PartnerResponse>.Failure(partner.Error);
        }

        partners.Add(partner.Value);

        auditLog.Record(
            nameof(Partner),
            partner.Value.Id.ToString(),
            "Created",
            after: Snapshot(partner.Value));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<PartnerResponse>.Success(ToResponse(partner.Value));
    }

    /// <summary>Reads one partner.</summary>
    /// <param name="id">The partner id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The partner, or <see cref="PartnerErrors.NotFound"/>.</returns>
    public async Task<Result<PartnerResponse>> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var partner = await partners.GetAsync(id, cancellationToken).ConfigureAwait(false);

        return partner is null
            ? Result<PartnerResponse>.Failure(PartnerErrors.NotFound)
            : Result<PartnerResponse>.Success(ToResponse(partner));
    }

    /// <summary>Reads a page of partners.</summary>
    /// <param name="cursor">Opaque cursor from a previous page, or null to start.</param>
    /// <param name="limit">Requested page size; clamped to the allowed range.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A page of partners, or a cursor error.</returns>
    public async Task<Result<Page<PartnerResponse>>> ListAsync(
        string? cursor,
        int? limit,
        CancellationToken cancellationToken)
    {
        var afterId = Cursor.Decode(cursor);
        if (afterId.IsFailure)
        {
            return Result<Page<PartnerResponse>>.Failure(afterId.Error);
        }

        var pageSize = PageLimits.Clamp(limit);

        var rows = await partners
            .ListAsync(afterId.Value, pageSize + 1, cancellationToken)
            .ConfigureAwait(false);

        var hasMore = rows.Count > pageSize;
        var items = (hasMore ? rows.Take(pageSize) : rows).Select(ToResponse).ToList();

        var nextCursor = hasMore && items.Count > 0 ? Cursor.Encode(items[^1].Id) : null;

        return Result<Page<PartnerResponse>>.Success(
            new Page<PartnerResponse>(items, nextCursor));
    }

    /// <summary>Updates a partner's commercial record.</summary>
    /// <param name="id">The partner id.</param>
    /// <param name="request">The requested changes.</param>
    /// <param name="expectedRowVersion">Row version from the caller's <c>If-Match</c> header.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated partner, or a validation, concurrency or not-found error.</returns>
    public async Task<Result<PartnerResponse>> UpdateAsync(
        Guid id,
        UpdatePartnerRequest request,
        byte[] expectedRowVersion,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(expectedRowVersion);

        var partner = await partners.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (partner is null)
        {
            return Result<PartnerResponse>.Failure(PartnerErrors.NotFound);
        }

        if (!partner.RowVersion.AsSpan().SequenceEqual(expectedRowVersion))
        {
            return Result<PartnerResponse>.Failure(ConcurrencyErrors.ETagStale);
        }

        var before = Snapshot(partner);

        var update = partner.Update(
            request.LegalName,
            request.ContactEmail,
            request.ContactPhone,
            request.RatePercent);

        if (update.IsFailure)
        {
            return Result<PartnerResponse>.Failure(update.Error);
        }

        // A rate change decides what the partner is paid, so invariant 9 wants the actor named.
        auditLog.Record(nameof(Partner), partner.Id.ToString(), "Updated", before, Snapshot(partner));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<PartnerResponse>.Success(ToResponse(partner));
    }

    /// <summary>Issues or rotates a partner's credentials (spec section 12.6, step 3).</summary>
    /// <param name="id">The partner id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The credentials, returned exactly once, or an error.</returns>
    /// <remarks>
    /// The provider is called <em>before</em> anything is committed here, and the local record is
    /// written only once it has confirmed. The other order would leave a partner that reads as
    /// credentialed with nothing that can authenticate — and since activation only checks that
    /// the record exists, the operator would then take it live.
    ///
    /// The reverse failure is possible and is the lesser one: the provider rotates, the commit
    /// fails, and the response never arrives. The partner is locked out until somebody rotates
    /// again, which is visible and fixable, rather than silently live and broken.
    /// </remarks>
    public async Task<Result<IssuedCredentialsResponse>> IssueCredentialsAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        var partner = await partners.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (partner is null)
        {
            return Result<IssuedCredentialsResponse>.Failure(PartnerErrors.NotFound);
        }

        var channelId = await partners
            .FindChannelIdAsync(id, cancellationToken)
            .ConfigureAwait(false);

        var issued = await credentials
            .IssueAsync(
                new PartnerCredentialRequest(
                    partner.OrganizationId,
                    partner.Id,
                    channelId,
                    partner.ClientId),
                cancellationToken)
            .ConfigureAwait(false);

        if (issued.IsFailure)
        {
            return Result<IssuedCredentialsResponse>.Failure(issued.Error);
        }

        var rotation = partner.ClientId is not null;

        var recorded = partner.RecordCredentials(
            issued.Value.ClientId,
            timeProvider.GetUtcNow());

        if (recorded.IsFailure)
        {
            return Result<IssuedCredentialsResponse>.Failure(recorded.Error);
        }

        // The audit row records that credentials changed and never what they are.
        auditLog.Record(
            nameof(Partner),
            partner.Id.ToString(),
            rotation ? "CredentialsRotated" : "CredentialsIssued",
            after: JsonSerializer.Serialize(new { clientId = issued.Value.ClientId }));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<IssuedCredentialsResponse>.Success(new IssuedCredentialsResponse(
            issued.Value.ClientId,
            issued.Value.Secret,
            issued.Value.TokenEndpoint));
    }

    /// <summary>Registers or replaces a partner's webhook (spec section 12.6, step 5).</summary>
    /// <param name="id">The partner id.</param>
    /// <param name="request">The endpoint and optional secret.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The registration with its secret, returned once, or an error.</returns>
    public async Task<Result<RegisteredWebhookResponse>> RegisterWebhookAsync(
        Guid id,
        RegisterWebhookRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var partner = await partners.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (partner is null)
        {
            return Result<RegisteredWebhookResponse>.Failure(PartnerErrors.NotFound);
        }

        var supplied = request.Secret?.Trim();
        if (supplied is { Length: > 0 } && supplied.Length < MinimumWebhookSecretLength)
        {
            return Result<RegisteredWebhookResponse>.Failure(PartnerErrors.WebhookSecretRequired);
        }

        // Generated when the caller supplies none, which is the better default: an integrator
        // who has to invent one tends to invent a memorable one.
        var secret = string.IsNullOrEmpty(supplied)
            ? Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            : supplied;

        var registered = partner.RegisterWebhook(
            request.Url,
            secrets.Protect(secret),
            timeProvider.GetUtcNow());

        if (registered.IsFailure)
        {
            return Result<RegisteredWebhookResponse>.Failure(registered.Error);
        }

        auditLog.Record(
            nameof(Partner),
            partner.Id.ToString(),
            "WebhookRegistered",
            after: JsonSerializer.Serialize(new { url = partner.WebhookUrl }));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<RegisteredWebhookResponse>.Success(
            new RegisteredWebhookResponse(partner.WebhookUrl!, secret));
    }

    /// <summary>Takes a partner live.</summary>
    /// <param name="id">The partner id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The partner, or a not-found or readiness error.</returns>
    public Task<Result<PartnerResponse>> ActivateAsync(
        Guid id,
        CancellationToken cancellationToken) =>
        ChangeStatusAsync(id, activate: true, cancellationToken);

    /// <summary>Stops a partner. Admissions already sold stay valid.</summary>
    /// <param name="id">The partner id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The partner, or <see cref="PartnerErrors.NotFound"/>.</returns>
    public Task<Result<PartnerResponse>> SuspendAsync(
        Guid id,
        CancellationToken cancellationToken) =>
        ChangeStatusAsync(id, activate: false, cancellationToken);

    private async Task<Result<PartnerResponse>> ChangeStatusAsync(
        Guid id,
        bool activate,
        CancellationToken cancellationToken)
    {
        var partner = await partners.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (partner is null)
        {
            return Result<PartnerResponse>.Failure(PartnerErrors.NotFound);
        }

        var before = Snapshot(partner);

        var changed = activate ? partner.Activate() : partner.Suspend();
        if (changed.IsFailure)
        {
            return Result<PartnerResponse>.Failure(changed.Error);
        }

        auditLog.Record(
            nameof(Partner),
            partner.Id.ToString(),
            activate ? "Activated" : "Suspended",
            before,
            Snapshot(partner));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<PartnerResponse>.Success(ToResponse(partner));
    }

    private static PartnerResponse ToResponse(Partner partner) => new(
        partner.Id,
        partner.LegalName,
        partner.ContactEmail,
        partner.ContactPhone,
        partner.PaymentMode,
        partner.RatePercent,
        partner.Status,
        partner.ClientId,
        partner.CredentialsIssuedAt,
        partner.WebhookUrl,
        partner.WebhookRegisteredAt,
        ETag.Format(partner.RowVersion));

    private static string Snapshot(Partner partner) => JsonSerializer.Serialize(new
    {
        legalName = partner.LegalName,
        contactEmail = partner.ContactEmail,
        contactPhone = partner.ContactPhone,
        paymentMode = partner.PaymentMode.ToString(),
        ratePercent = partner.RatePercent,
        status = partner.Status.ToString(),
        clientId = partner.ClientId,
        webhookUrl = partner.WebhookUrl,
    });
}
