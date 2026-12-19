using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Api;

/// <summary>
/// Token validation on the real pipeline.
/// </summary>
/// <remarks>
/// Needs the database even though none of these cases reads a domain table: every authorized
/// endpoint now checks the caller's recorded access status, so an authenticated request touches
/// SQL (<c>UserStatusMiddleware</c>, ADR 0004).
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class AuthenticationTests : IAsyncLifetime
{
    private readonly TicketingApiFactory _factory;

    public AuthenticationTests(DatabaseFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);

        _factory = new TicketingApiFactory();
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private HttpClient CreateClient(string? token)
    {
        var client = _factory.CreateClient();
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    [Fact]
    public async Task WhoAmI_WithoutToken_Returns401()
    {
        using var client = CreateClient(null);

        using var response = await client.GetAsync(
            new Uri("/api/v1/whoami", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task WhoAmI_WithValidToken_ReturnsCallerDetails()
    {
        // This is M1's exit criterion: an authenticated endpoint works.
        var org = Guid.CreateVersion7();
        var token = TicketingApiFactory.CreateToken(
            organizationId: org,
            roles: ["OrgAdmin"],
            scopes: ["catalog:read", "orders:write"]);

        using var client = CreateClient(token);
        using var response = await client.GetAsync(
            new Uri("/api/v1/whoami", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;

        root.GetProperty("organizationId").GetGuid().ShouldBe(org);
        root.GetProperty("roles").EnumerateArray().Select(e => e.GetString()).ShouldContain("OrgAdmin");
        root.GetProperty("scopes").EnumerateArray().Select(e => e.GetString()).ShouldContain("orders:write");
    }

    [Fact]
    public async Task RoleProtectedEndpoint_WithRolesClaimToken_IsAuthorized()
    {
        // The claim name the API reads for roles must be the one Keycloak actually emits:
        // its realm-roles mapper writes a flat "roles" array, and MapInboundClaims is off, so
        // nothing rewrites it. When this was ClaimTypes.Role instead, a genuine Keycloak token
        // authenticated fine and then got 403 from every role policy in the API.
        var token = TicketingApiFactory.CreateToken(
            organizationId: Guid.CreateVersion7(),
            roles: ["OrgAdmin"]);

        using var client = CreateClient(token);
        using var response = await client.GetAsync(
            new Uri("/api/v1/venues", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task RoleProtectedEndpoint_WithLegacyRoleClaimTypeToken_Returns403()
    {
        // The other half of the contract, and the part that pins it: a token carrying roles
        // under the WS-Federation ClaimTypes.Role URI grants nothing. Without this case,
        // changing RoleClaimType back would leave the suite green, because every other test
        // mints whatever shape the factory happens to produce.
        var token = CreateTokenWithRoleClaimType(ClaimTypes.Role, "OrgAdmin");

        using var client = CreateClient(token);
        using var response = await client.GetAsync(
            new Uri("/api/v1/venues", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    /// <summary>
    /// Mints a token whose role claims use an arbitrary claim name. Deliberately local to this
    /// test rather than an option on <see cref="TicketingApiFactory.CreateToken"/>: the factory
    /// should only be able to produce the shape a real caller presents.
    /// </summary>
    private static string CreateTokenWithRoleClaimType(string roleClaimType, params string[] roles)
    {
        var claims = new List<Claim>
        {
            new("preferred_username", "test-user"),
            new("sub", Guid.CreateVersion7().ToString()),
            new("org_id", Guid.CreateVersion7().ToString()),
        };

        claims.AddRange(roles.Select(role => new Claim(roleClaimType, role)));

        var key = new SymmetricSecurityKey(
            Encoding.UTF8.GetBytes(TicketingApiFactory.SigningKey));

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = TicketingApiFactory.Issuer,
            Audience = TicketingApiFactory.Audience,
            Subject = new ClaimsIdentity(claims),
            Expires = DateTime.UtcNow.AddMinutes(15),
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256),
        });
    }

    [Fact]
    public async Task WhoAmI_TokenForAnotherAudience_Returns401()
    {
        // A token minted for a different resource server must not be accepted here, or any
        // service sharing the identity provider could be replayed against this API.
        var token = TicketingApiFactory.CreateToken(audience: "some-other-api");

        using var client = CreateClient(token);
        using var response = await client.GetAsync(
            new Uri("/api/v1/whoami", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task WhoAmI_TokenFromAnotherIssuer_Returns401()
    {
        var token = TicketingApiFactory.CreateToken(issuer: "https://attacker.example.com");

        using var client = CreateClient(token);
        using var response = await client.GetAsync(
            new Uri("/api/v1/whoami", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task WhoAmI_ExpiredToken_Returns401()
    {
        // Comfortably beyond the 30 second clock skew the spec allows.
        var token = TicketingApiFactory.CreateToken(expires: DateTime.UtcNow.AddMinutes(-10));

        using var client = CreateClient(token);
        using var response = await client.GetAsync(
            new Uri("/api/v1/whoami", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task WhoAmI_TamperedSignature_Returns401()
    {
        var token = TicketingApiFactory.CreateToken(organizationId: Guid.CreateVersion7());
        var parts = token.Split('.');
        var tampered = string.Join('.', parts[0], parts[1], new string('A', parts[2].Length));

        using var client = CreateClient(tampered);
        using var response = await client.GetAsync(
            new Uri("/api/v1/whoami", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task WhoAmI_ChannelComesFromTheTokenNotTheRequest()
    {
        // Spec section 8: the channel is read from the token's claim, never from the request,
        // so a client cannot claim another channel's prices or inventory.
        var channel = Guid.CreateVersion7();
        var token = TicketingApiFactory.CreateToken(
            organizationId: Guid.CreateVersion7(),
            channelId: channel);

        using var client = CreateClient(token);
        using var response = await client.GetAsync(
            new Uri($"/api/v1/whoami?channel_id={Guid.CreateVersion7()}", UriKind.Relative),
            TestContext.Current.CancellationToken);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var document = JsonDocument.Parse(body);

        document.RootElement.GetProperty("channelId").GetGuid().ShouldBe(channel);
    }

    [Fact]
    public async Task ApiVersion_IsReportedOnTheResponse()
    {
        var token = TicketingApiFactory.CreateToken(organizationId: Guid.CreateVersion7());

        using var client = CreateClient(token);
        using var response = await client.GetAsync(
            new Uri("/api/v1/whoami", UriKind.Relative), TestContext.Current.CancellationToken);

        response.Headers.GetValues("api-supported-versions").ShouldContain("1.0");
    }
}
