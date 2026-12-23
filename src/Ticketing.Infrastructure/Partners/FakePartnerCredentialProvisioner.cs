using System.Collections.Concurrent;
using System.Security.Cryptography;
using Ticketing.Application.Partners;
using Ticketing.Domain.Common;

namespace Ticketing.Infrastructure.Partners;

/// <summary>
/// In-memory partner credentials, for tests and for a host with no identity provider configured.
/// </summary>
/// <remarks>
/// The same arrangement CLAUDE.md requires for payments: the fake answers the same contract the
/// real adapter does, so what a test proves about the caller still holds. It is a *dependency*
/// substitution, not a configuration one, which is the line ADR 0007 draws.
///
/// It enforces the two behaviours callers depend on: a client id stays stable across rotations,
/// and every rotation returns a different secret. A fake that returned the same secret twice
/// would let a broken rotation path pass.
/// </remarks>
internal sealed class FakePartnerCredentialProvisioner : IPartnerCredentialProvisioner
{
    private static readonly ConcurrentDictionary<string, string> Secrets =
        new(StringComparer.Ordinal);

    /// <summary>Forgets every issued credential, so one test cannot see another's.</summary>
    public static void Reset() => Secrets.Clear();

    /// <summary>The secret last issued for a client, or null. For assertions only.</summary>
    /// <param name="clientId">The client id.</param>
    /// <returns>The current secret, or null when none was issued.</returns>
    public static string? SecretFor(string clientId) =>
        Secrets.TryGetValue(clientId, out var secret) ? secret : null;

    /// <inheritdoc />
    public Task<Result<IssuedCredentials>> IssueAsync(
        PartnerCredentialRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var clientId = request.ExistingClientId ?? $"partner-{request.PartnerId:N}";
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

        Secrets[clientId] = secret;

        return Task.FromResult(
            Result<IssuedCredentials>.Success(new IssuedCredentials(
                clientId,
                secret,
                TokenEndpoint: "https://identity.invalid/realms/ticketing/protocol/openid-connect/token")));
    }
}
