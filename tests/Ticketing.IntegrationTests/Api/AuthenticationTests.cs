using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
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
