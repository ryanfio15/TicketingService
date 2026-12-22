using Ticketing.Domain.Common;

namespace Ticketing.Application.Partners;

/// <summary>
/// Credentials just issued for a partner. The secret appears here and nowhere else.
/// </summary>
/// <param name="ClientId">The identity provider's client id.</param>
/// <param name="Secret">
/// The client secret, in plaintext, for the single response that returns it to the operator.
/// Never stored by this system and never logged.
/// </param>
/// <param name="TokenEndpoint">
/// Where the partner exchanges these for an access token. The provider is what knows this, so it
/// travels with the credentials rather than being read from this service's own configuration,
/// where it would be the JWT *authority* and only incidentally the same URL.
/// </param>
public sealed record IssuedCredentials(string ClientId, string Secret, string TokenEndpoint);

/// <summary>
/// Creates and rotates a partner's machine credentials at the identity provider
/// (spec section 12.6, step 3).
/// </summary>
/// <remarks>
/// A port because the credentials do not live here. ADR 0004 drew this boundary: identity and
/// role grants belong to the OIDC provider, and this system keeps the record of what was
/// approved. The rule it settled applies directly — an endpoint must not answer 201 for an
/// outward-facing action that did not happen — so this is a real adapter against Keycloak's
/// admin API rather than a local table of secrets that nothing authenticates against.
///
/// Tests substitute a fake, the same arrangement CLAUDE.md requires for payments: the fake
/// answers the same contract, so what it proves about the caller still holds.
/// </remarks>
public interface IPartnerCredentialProvisioner
{
    /// <summary>Creates a client for a partner, or rotates the secret of its existing one.</summary>
    /// <param name="request">Which partner, channel and organization the client is for.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// The client id and the one-time secret, or
    /// <see cref="Domain.Partners.PartnerErrors.CredentialProvisioningFailed"/> when the provider
    /// refused or could not be reached.
    /// </returns>
    /// <remarks>
    /// Failure must leave nothing changed at the provider that this system does not know about.
    /// Rotation is the dangerous direction: a rotated secret the caller never received locks the
    /// partner out until somebody rotates it again, so the new secret is returned before this
    /// system records anything.
    /// </remarks>
    Task<Result<IssuedCredentials>> IssueAsync(
        PartnerCredentialRequest request,
        CancellationToken cancellationToken);
}

/// <summary>What the provider needs to mint a partner's client.</summary>
/// <param name="OrganizationId">Becomes the client's hardcoded <c>org_id</c> claim.</param>
/// <param name="PartnerId">Becomes the client's hardcoded <c>partner_id</c> claim.</param>
/// <param name="ChannelId">
/// Becomes the client's hardcoded <c>channel_id</c> claim, or null when the partner has no
/// channel yet. A partner token with no channel can quote but cannot open a cart, because the
/// cart path resolves the claim and finds nothing.
/// </param>
/// <param name="ExistingClientId">
/// The client to rotate, or null to create one. Passed explicitly rather than looked up so the
/// adapter never has to decide between creating and rotating on incomplete information.
/// </param>
public sealed record PartnerCredentialRequest(
    Guid OrganizationId,
    Guid PartnerId,
    Guid? ChannelId,
    string? ExistingClientId);
