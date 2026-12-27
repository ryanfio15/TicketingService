using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;
using Ticketing.Application.Partners;
using Ticketing.Domain.Common;
using Ticketing.Domain.Partners;

namespace Ticketing.Infrastructure.Partners;

/// <summary>
/// Mints partner clients through Keycloak's administration API (spec section 12.6, step 3).
/// </summary>
/// <remarks>
/// The client it creates is deliberately the same shape as <c>ticketing-partner</c> in
/// <c>docker/keycloak/ticketing-realm.json</c>: confidential, service accounts enabled, with
/// hardcoded <c>org_id</c>, <c>partner_id</c> and <c>channel_id</c> claims and an audience
/// mapper for the API. Those claims are hardcoded on the client rather than taken from the
/// request for the reason invariant 7 exists — a partner that could assert its own channel could
/// sell from another partner's allotment.
///
/// Every call reports failure as a <see cref="Result"/> rather than throwing. An operator
/// onboarding a partner when Keycloak is down should see "nothing was changed", not a 500.
/// </remarks>
/// <param name="httpClient">Configured with resilience by the composition root.</param>
/// <param name="options">Provider location and credentials.</param>
/// <param name="logger">Diagnostics. Never receives a secret.</param>
internal sealed partial class KeycloakPartnerCredentialProvisioner(
    HttpClient httpClient,
    IOptions<KeycloakOptions> options,
    ILogger<KeycloakPartnerCredentialProvisioner> logger) : IPartnerCredentialProvisioner
{
    /// <summary>Name of the typed client, so the composition root and this class agree.</summary>
    public const string HttpClientName = "keycloak-admin";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <inheritdoc />
    public async Task<Result<IssuedCredentials>> IssueAsync(
        PartnerCredentialRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            var token = await AdminTokenAsync(cancellationToken).ConfigureAwait(false);
            if (token is null)
            {
                return Result<IssuedCredentials>.Failure(
                    PartnerErrors.CredentialProvisioningFailed);
            }

            var clientId = request.ExistingClientId
                ?? $"partner-{request.PartnerId:N}";

            // The internal id Keycloak uses in its admin URLs, which is not the clientId.
            var internalId = await FindClientAsync(token, clientId, cancellationToken)
                .ConfigureAwait(false);

            if (internalId is null)
            {
                internalId = await CreateClientAsync(token, clientId, request, cancellationToken)
                    .ConfigureAwait(false);

                if (internalId is null)
                {
                    return Result<IssuedCredentials>.Failure(
                        PartnerErrors.CredentialProvisioningFailed);
                }
            }
            else if (!await UpdateClaimsAsync(token, internalId, request, cancellationToken)
                .ConfigureAwait(false))
            {
                return Result<IssuedCredentials>.Failure(
                    PartnerErrors.CredentialProvisioningFailed);
            }

            // Rotating is the same call as issuing for an existing client: Keycloak generates a
            // new secret and invalidates the old one. The partner is locked out from this moment
            // until they take the value below, which is why the endpoint returns it exactly once
            // and the caller is told so.
            var secret = await RegenerateSecretAsync(token, internalId, cancellationToken)
                .ConfigureAwait(false);

            return secret is null
                ? Result<IssuedCredentials>.Failure(PartnerErrors.CredentialProvisioningFailed)
                : Result<IssuedCredentials>.Success(new IssuedCredentials(
                    clientId,
                    secret,
                    TokenEndpoint: new Uri(
                        new Uri(options.Value.BaseUrl.TrimEnd('/') + "/"),
                        $"realms/{options.Value.Realm}/protocol/openid-connect/token").ToString()));
        }
        catch (HttpRequestException ex)
        {
            // Unreachable, refused, or a transport fault after the resilience handler gave up.
            ProvisioningFailed(logger, request.PartnerId, ex);

            return Result<IssuedCredentials>.Failure(PartnerErrors.CredentialProvisioningFailed);
        }
        catch (ExecutionRejectedException ex)
        {
            // The resilience handler's own exceptions: it timed out, or its circuit is open.
            ProvisioningFailed(logger, request.PartnerId, ex);

            return Result<IssuedCredentials>.Failure(PartnerErrors.CredentialProvisioningFailed);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            // A timeout rather than the caller giving up.
            ProvisioningFailed(logger, request.PartnerId, ex);

            return Result<IssuedCredentials>.Failure(PartnerErrors.CredentialProvisioningFailed);
        }
    }

    private async Task<string?> AdminTokenAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;

        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = settings.AdminClientId,
            ["client_secret"] = settings.AdminClientSecret,
        });

        using var response = await httpClient
            .PostAsync(
                new Uri($"realms/{settings.Realm}/protocol/openid-connect/token", UriKind.Relative),
                content,
                cancellationToken)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            AdminTokenRefused(logger, (int)response.StatusCode);

            return null;
        }

        var payload = await response.Content
            .ReadFromJsonAsync<TokenResponse>(Json, cancellationToken)
            .ConfigureAwait(false);

        return payload?.AccessToken;
    }

    private async Task<string?> FindClientAsync(
        string token,
        string clientId,
        CancellationToken cancellationToken)
    {
        using var request = Authorized(
            HttpMethod.Get,
            $"admin/realms/{options.Value.Realm}/clients?clientId={Uri.EscapeDataString(clientId)}",
            token);

        using var response = await httpClient
            .SendAsync(request, cancellationToken)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var clients = await response.Content
            .ReadFromJsonAsync<List<ClientRepresentation>>(Json, cancellationToken)
            .ConfigureAwait(false);

        return clients is { Count: > 0 } ? clients[0].Id : null;
    }

    private async Task<string?> CreateClientAsync(
        string token,
        string clientId,
        PartnerCredentialRequest partner,
        CancellationToken cancellationToken)
    {
        var settings = options.Value;

        var body = new
        {
            clientId,
            name = $"Partner {partner.PartnerId}",
            enabled = true,
            publicClient = false,
            serviceAccountsEnabled = true,
            standardFlowEnabled = false,
            directAccessGrantsEnabled = false,
            protocolMappers = MappersFor(partner),
            defaultClientScopes = new[] { "basic", "profile", "email", "roles" },
        };

        using var request = Authorized(
            HttpMethod.Post,
            $"admin/realms/{settings.Realm}/clients",
            token);

        request.Content = JsonContent.Create(body, options: Json);

        using var response = await httpClient
            .SendAsync(request, cancellationToken)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            ClientCreationRefused(logger, clientId, (int)response.StatusCode);

            return null;
        }

        // Keycloak answers 201 with a Location header and no body, so the internal id comes from
        // a follow-up lookup rather than from parsing that URL.
        return await FindClientAsync(token, clientId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Brings an existing client's claims up to date.</summary>
    /// <remarks>
    /// A partner may have been given credentials before it had a channel. Without this, rotating
    /// them would never add the claim, and its sales would go on counting as direct ones.
    /// </remarks>
    private async Task<bool> UpdateClaimsAsync(
        string token,
        string internalId,
        PartnerCredentialRequest partner,
        CancellationToken cancellationToken)
    {
        var path =
            $"admin/realms/{options.Value.Realm}/clients/{internalId}/protocol-mappers/models";

        using var list = Authorized(HttpMethod.Get, path, token);
        using var listed = await httpClient.SendAsync(list, cancellationToken).ConfigureAwait(false);

        if (!listed.IsSuccessStatusCode)
        {
            ClaimUpdateRefused(logger, (int)listed.StatusCode);

            return false;
        }

        var existing = await listed.Content
            .ReadFromJsonAsync<List<ProtocolMapper>>(Json, cancellationToken)
            .ConfigureAwait(false) ?? [];

        foreach (var wanted in MappersFor(partner))
        {
            var current = existing.Find(mapper => mapper.Name == wanted.Name);

            if (current is not null
                && wanted.Config.All(entry =>
                    current.Config.TryGetValue(entry.Key, out var value) && value == entry.Value))
            {
                continue;
            }

            using var request = current is null
                ? Authorized(HttpMethod.Post, path, token)
                : Authorized(HttpMethod.Put, $"{path}/{current.Id}", token);

            request.Content = JsonContent.Create(wanted with { Id = current?.Id }, options: Json);

            using var response = await httpClient
                .SendAsync(request, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                ClaimUpdateRefused(logger, (int)response.StatusCode);

                return false;
            }
        }

        return true;
    }

    private async Task<string?> RegenerateSecretAsync(
        string token,
        string internalId,
        CancellationToken cancellationToken)
    {
        using var request = Authorized(
            HttpMethod.Post,
            $"admin/realms/{options.Value.Realm}/clients/{internalId}/client-secret",
            token);

        using var response = await httpClient
            .SendAsync(request, cancellationToken)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            SecretRotationRefused(logger, (int)response.StatusCode);

            return null;
        }

        var credential = await response.Content
            .ReadFromJsonAsync<CredentialRepresentation>(Json, cancellationToken)
            .ConfigureAwait(false);

        return credential?.Value;
    }

    private static HttpRequestMessage Authorized(HttpMethod method, string path, string token)
    {
        var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        return request;
    }

    private List<ProtocolMapper> MappersFor(PartnerCredentialRequest partner)
    {
        var mappers = new List<ProtocolMapper>
        {
            HardcodedClaim("org-id", "org_id", partner.OrganizationId.ToString()),
            HardcodedClaim("partner-id", "partner_id", partner.PartnerId.ToString()),
            AudienceMapper(options.Value.Audience),
        };

        if (partner.ChannelId is { } channelId)
        {
            mappers.Add(HardcodedClaim("channel-id", "channel_id", channelId.ToString()));
        }

        return mappers;
    }

    private static ProtocolMapper HardcodedClaim(string name, string claim, string value) => new(
        Id: null,
        name,
        "openid-connect",
        "oidc-hardcoded-claim-mapper",
        new Dictionary<string, string>
        {
            ["claim.name"] = claim,
            ["claim.value"] = value,
            ["jsonType.label"] = "String",
            ["access.token.claim"] = "true",
            ["id.token.claim"] = "false",
        });

    private static ProtocolMapper AudienceMapper(string audience) => new(
        Id: null,
        $"audience-{audience}",
        "openid-connect",
        "oidc-audience-mapper",
        new Dictionary<string, string>
        {
            ["included.client.audience"] = audience,
            ["access.token.claim"] = "true",
            ["id.token.claim"] = "false",
        });
    [LoggerMessage(
        EventId = 6100,
        Level = LogLevel.Error,
        Message = "Partner credential provisioning failed for {PartnerId}.")]
    private static partial void ProvisioningFailed(ILogger logger, Guid partnerId, Exception ex);

    [LoggerMessage(
        EventId = 6101,
        Level = LogLevel.Error,
        Message = "The identity provider refused the administrative token request: {StatusCode}.")]
    private static partial void AdminTokenRefused(ILogger logger, int statusCode);

    [LoggerMessage(
        EventId = 6102,
        Level = LogLevel.Error,
        Message = "The identity provider refused to create client {ClientId}: {StatusCode}.")]
    private static partial void ClientCreationRefused(ILogger logger, string clientId, int statusCode);

    [LoggerMessage(
        EventId = 6103,
        Level = LogLevel.Error,
        Message = "The identity provider refused to rotate a client secret: {StatusCode}.")]
    private static partial void SecretRotationRefused(ILogger logger, int statusCode);

    [LoggerMessage(
        EventId = 6104,
        Level = LogLevel.Error,
        Message = "The identity provider refused to update a client's claims: {StatusCode}.")]
    private static partial void ClaimUpdateRefused(ILogger logger, int statusCode);

    private sealed record ProtocolMapper(
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Id,
        string Name,
        string Protocol,
        [property: JsonPropertyName("protocolMapper")] string Type,
        IReadOnlyDictionary<string, string> Config);

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken);

    private sealed record ClientRepresentation(string? Id);

    private sealed record CredentialRepresentation(string? Value);
}
