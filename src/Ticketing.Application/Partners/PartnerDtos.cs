using Ticketing.Domain.Channels;
using Ticketing.Domain.Partners;

namespace Ticketing.Application.Partners;

/// <summary>Request to create a partner.</summary>
/// <param name="LegalName">The name on the contract.</param>
/// <param name="ContactEmail">Where statements and incident notices go.</param>
/// <param name="ContactPhone">Optional telephone contact.</param>
/// <param name="PaymentMode">
/// Who collects the buyer's money. <c>Collected</c> means we take it and owe the partner
/// commission; <c>OnAccount</c> means they took it and owe us the net rate.
/// </param>
/// <param name="RatePercent">
/// Commission under <c>Collected</c>, net rate under <c>OnAccount</c>. 0 to 100.
/// </param>
public sealed record CreatePartnerRequest(
    string? LegalName,
    string? ContactEmail,
    string? ContactPhone,
    ChannelPaymentMode PaymentMode = ChannelPaymentMode.Collected,
    decimal RatePercent = 0m);

/// <summary>Request to update a partner's commercial record.</summary>
/// <param name="LegalName">The name on the contract.</param>
/// <param name="ContactEmail">Where statements go.</param>
/// <param name="ContactPhone">Optional telephone contact.</param>
/// <param name="RatePercent">Commission or net rate, 0 to 100.</param>
/// <remarks>
/// The payment mode is absent deliberately: it decides which direction money flows and is baked
/// into every statement already produced.
/// </remarks>
public sealed record UpdatePartnerRequest(
    string? LegalName,
    string? ContactEmail,
    string? ContactPhone,
    decimal RatePercent);

/// <summary>Request to register or replace a partner's webhook.</summary>
/// <param name="Url">An absolute HTTPS endpoint.</param>
/// <param name="Secret">
/// The signing secret, or null to have one generated. A supplied secret must be at least 32
/// characters, because it is the only thing standing between a receiver and a forged delivery.
/// </param>
public sealed record RegisterWebhookRequest(string? Url, string? Secret);

/// <summary>A partner as returned by the API.</summary>
/// <param name="Id">Identity.</param>
/// <param name="LegalName">The name on the contract.</param>
/// <param name="ContactEmail">Where statements go.</param>
/// <param name="ContactPhone">Telephone contact, if any.</param>
/// <param name="PaymentMode">Who collects the buyer's money.</param>
/// <param name="RatePercent">Commission or net rate.</param>
/// <param name="Status">Where the partner is in the onboarding sequence.</param>
/// <param name="ClientId">The provider's client id, or null before credentials are issued.</param>
/// <param name="CredentialsIssuedAt">When credentials were last issued or rotated.</param>
/// <param name="WebhookUrl">Where events are delivered, or null.</param>
/// <param name="WebhookRegisteredAt">When the webhook was last registered.</param>
/// <param name="ETag">Concurrency token. Send it back in <c>If-Match</c> on updates.</param>
/// <remarks>
/// Carries no secret of any kind. The client secret exists only in the one response that issued
/// it, and the webhook secret only in the encrypted column.
/// </remarks>
public sealed record PartnerResponse(
    Guid Id,
    string LegalName,
    string ContactEmail,
    string? ContactPhone,
    ChannelPaymentMode PaymentMode,
    decimal RatePercent,
    PartnerStatus Status,
    string? ClientId,
    DateTimeOffset? CredentialsIssuedAt,
    string? WebhookUrl,
    DateTimeOffset? WebhookRegisteredAt,
    string ETag);

/// <summary>Credentials, returned exactly once.</summary>
/// <param name="ClientId">The client id to authenticate with.</param>
/// <param name="Secret">
/// The client secret. This is the only time it is ever returned: it is stored hashed at the
/// identity provider and not at all here, so a lost secret is rotated rather than recovered.
/// </param>
/// <param name="TokenEndpoint">
/// Where to exchange them for an access token, so an integrator has everything needed in one
/// response rather than in a separate document.
/// </param>
public sealed record IssuedCredentialsResponse(
    string ClientId,
    string Secret,
    string TokenEndpoint);

/// <summary>A registered webhook, with its secret returned once.</summary>
/// <param name="Url">Where deliveries go.</param>
/// <param name="Secret">
/// The signing secret, returned only when this call set it. Deliveries carry an
/// <c>X-Signature</c> header holding the HMAC-SHA256 of the body under this value.
/// </param>
public sealed record RegisteredWebhookResponse(string Url, string Secret);
