using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Options;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Api;

/// <summary>
/// Cross-origin access for the first-party interfaces (ADR 0029).
/// </summary>
/// <remarks>
/// <para>
/// These cases are about <em>where</em> <c>UseCors</c> sits as much as what the policy says. A
/// preflight carries no <c>Authorization</c> header, so CORS placed after authentication refuses
/// it and the browser never sends the real request; a preflight placed after the rate limiter
/// spends a permit, halving every browser client's effective limit. Both faults look like a
/// working API when tested with anything that is not a browser, which is what these assert
/// instead.
/// </para>
/// <para>
/// Needs the database for the reason <c>AuthenticationTests</c> gives: an authorized request
/// reads the caller's access status (ADR 0004).
/// </para>
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class CrossOriginTests : IAsyncLifetime
{
    private const string Interface = "https://admin.ticketing.test";

    private readonly DatabaseFixture _fixture;

    // Null until a case asks for one: the startup cases own theirs, because a host that refuses
    // to start has no client to hand back.
    private TicketingApiFactory? _factory;

    public CrossOriginTests(DatabaseFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);

        _fixture = fixture;
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }
    }

    [Fact]
    public async Task Preflight_FromAnAllowedOrigin_IsGrantedWithoutAToken()
    {
        using var client = CreateClient(Interface);

        using var request = new HttpRequestMessage(
            HttpMethod.Options, new Uri("/api/v1/whoami", UriKind.Relative));
        request.Headers.Add("Origin", Interface);
        request.Headers.Add("Access-Control-Request-Method", "GET");
        request.Headers.Add("Access-Control-Request-Headers", "authorization");

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // Deliberately not just "has the header". A 401 here is the failure mode that matters:
        // it means CORS was placed after authentication, and no browser would ever reach the
        // endpoint behind it.
        response.StatusCode.ShouldNotBe(HttpStatusCode.Unauthorized);
        response.StatusCode.ShouldNotBe(HttpStatusCode.TooManyRequests);
        Origins(response).ShouldContain(Interface);
    }

    [Fact]
    public async Task Response_ToAnAllowedOrigin_ExposesTheHeadersAnInterfaceHasToRead()
    {
        var token = TicketingApiFactory.CreateToken(
            organizationId: Guid.CreateVersion7(),
            roles: ["OrgAdmin"]);

        using var client = CreateClient(Interface);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using var request = new HttpRequestMessage(
            HttpMethod.Get, new Uri("/api/v1/whoami", UriKind.Relative));
        request.Headers.Add("Origin", Interface);

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        Origins(response).ShouldContain(Interface);

        // Without this a browser hides ETag from the interface, which then cannot send If-Match
        // back and so cannot perform a single admin update (CLAUDE.md API conventions).
        var exposed = response.Headers.TryGetValues("Access-Control-Expose-Headers", out var values)
            ? values.SelectMany(v => v.Split(',', StringSplitOptions.TrimEntries)).ToArray()
            : [];

        exposed.ShouldContain(header => string.Equals(header, "ETag", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Request_FromAnOriginThatIsNotConfigured_IsNotGrantedAccess()
    {
        using var client = CreateClient(Interface);

        using var request = new HttpRequestMessage(
            HttpMethod.Get, new Uri("/api/v1/whoami", UriKind.Relative));
        request.Headers.Add("Origin", "https://not-ours.example.com");

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        // The API still answers -- CORS is enforced by the browser, not the server -- but without
        // this header the browser refuses to let the calling page read the body, which is the
        // whole protection.
        Origins(response).ShouldBeEmpty();
    }

    [Fact]
    public void Startup_WhenAnOriginIsAWildcard_Fails()
    {
        // The fault this guards against is a one-character edit that AddPolicy accepts happily
        // and that then lets any site read an organization's data with the visitor's own token.
        // Failing to boot is the only place it can be caught reliably.
        using var factory = Factory("*");

        var thrown = Should.Throw<OptionsValidationException>(() => factory.Services);

        thrown.Message.ShouldContain("AllowedOrigins");
    }

    [Theory]
    [InlineData("https://admin.ticketing.test/")]
    [InlineData("https://admin.ticketing.test/admin")]
    [InlineData("admin.ticketing.test")]
    public void Startup_WhenAnOriginIsNotAnOrigin_Fails(string configured)
    {
        // WithOrigins silently matches nothing for any of these, so sign-in would appear to work
        // and every call from the interface would fail in the browser with no server-side trace.
        using var factory = Factory(configured);

        Should.Throw<OptionsValidationException>(() => factory.Services);
    }

    private static string[] Origins(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Access-Control-Allow-Origin", out var values)
            ? [.. values]
            : [];

    private TicketingApiFactory Factory(string origin)
    {
        var factory = new TicketingApiFactory();
        factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = _fixture.ConnectionString;

        // One origin, named in full, exactly as a deployment configures it. The value differs per
        // environment by design (ADR 0029), so configuring it here is not the harness telling the
        // host something production contradicts -- the mechanism under test is the same one.
        factory.ConfigurationOverrides["BrowserClients:AllowedOrigins:0"] = origin;

        return factory;
    }

    private HttpClient CreateClient(string origin)
    {
        _factory = Factory(origin);

        return _factory.CreateClient();
    }
}
