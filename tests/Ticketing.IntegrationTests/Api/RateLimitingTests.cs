using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Api.Authentication;
using Ticketing.Api.RateLimiting;
using Ticketing.Application.Abstractions;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Api;

/// <summary>
/// Rate limiting (docs/design/phase1.md section 5).
/// </summary>
/// <remarks>
/// Driven over HTTP with the limits turned down by configuration, so a test can exhaust a policy
/// in a few requests rather than six hundred. The limits are host configuration, and ADR 0007
/// forbids a test substituting one only where doing so would assert against a shape no
/// deployment uses — a smaller permit count is the same shape, and the section 5 defaults are
/// themselves asserted separately by <see cref="RateLimitingDefaultsTests"/>.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class RateLimitingTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly Guid _organizationId = Guid.CreateVersion7();

    public RateLimitingTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
        _factory = new TicketingApiFactory();
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;

        // Three requests a minute on the read policy, which every catalog endpoint uses.
        _factory.ConfigurationOverrides["RateLimiting:Policies:read:PermitLimit"] = "3";
        _factory.ConfigurationOverrides["RateLimiting:Policies:read:WindowSeconds"] = "60";
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Allowed_RequestsAreNotRejected()
    {
        // The load-bearing test. StoreBackedRateLimiter's synchronous path always reports
        // failure, because the counter is a network hop away and blocking on it would put I/O on
        // the request thread. That is only correct while ASP.NET Core's middleware falls through
        // to the asynchronous path. If a framework version ever stopped, every request would be
        // refused, so this asserts the fall-through rather than trusting it.
        using var client = CreateClient();

        using var response = await client.GetAsync(VenuesUri, Token);

        response.StatusCode.ShouldNotBe(
            HttpStatusCode.TooManyRequests,
            "the first request of a window must never be rejected");
    }

    [Fact]
    public async Task Exceeding_ThePolicy_Answers429WithProblemDetailsAndRetryAfter()
    {
        using var client = CreateClient();

        for (var i = 0; i < 3; i++)
        {
            using var allowed = await client.GetAsync(VenuesUri, Token);
            allowed.StatusCode.ShouldNotBe(HttpStatusCode.TooManyRequests);
        }

        using var refused = await client.GetAsync(VenuesUri, Token);

        refused.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);

        // The contract requires a problem document on every error, and the limiter runs before
        // MVC, so nothing else would write one.
        refused.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");

        var problem = await refused.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe("RATE_LIMIT_EXCEEDED");
        problem.Status.ShouldBe(429);

        // Retry-After tells the client when to come back, which is the whole point of 429.
        refused.Headers.RetryAfter.ShouldNotBeNull();
        refused.Headers.RetryAfter!.Delta!.Value.TotalSeconds.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task Every_ResponseCarriesTheRateLimitHeaders()
    {
        using var client = CreateClient();

        using var response = await client.GetAsync(VenuesUri, Token);

        // Spec section 5 puts these on *every* response, not only rejections. The framework
        // surfaces a lease to the application only when it rejects, which is why the limiter
        // writes them itself.
        response.Headers.GetValues("RateLimit-Limit").Single().ShouldBe("3");
        response.Headers.GetValues("RateLimit-Remaining").Single().ShouldBe("2");
        response.Headers.Contains("RateLimit-Reset").ShouldBeTrue();
    }

    [Fact]
    public async Task Remaining_CountsDownAcrossRequests()
    {
        using var client = CreateClient();

        using var first = await client.GetAsync(VenuesUri, Token);
        using var second = await client.GetAsync(VenuesUri, Token);

        first.Headers.GetValues("RateLimit-Remaining").Single().ShouldBe("2");
        second.Headers.GetValues("RateLimit-Remaining").Single().ShouldBe("1");
    }

    [Fact]
    public async Task Limits_ArePartitionedByClientRatherThanShared()
    {
        // One client exhausting its allowance must not refuse everybody else. Partitioning by a
        // value the caller could set freely would let exactly that happen on purpose.
        using var heavy = CreateClient(subject: "heavy-user");

        for (var i = 0; i < 4; i++)
        {
            using var _ = await heavy.GetAsync(VenuesUri, Token);
        }

        using var exhausted = await heavy.GetAsync(VenuesUri, Token);
        exhausted.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);

        using var other = CreateClient(subject: "quiet-user");
        using var unaffected = await other.GetAsync(VenuesUri, Token);

        unaffected.StatusCode.ShouldNotBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Limits_ForAnApp_AreSharedByAllItsTokens()
    {
        // Keycloak gives an app's token a subject as well, so it must still count as one client.
        using var first = CreateClient(subject: "a", clientId: "partner-1");
        using var second = CreateClient(subject: "b", clientId: "partner-1");

        for (var i = 0; i < 3; i++)
        {
            using var _ = await first.GetAsync(VenuesUri, Token);
        }

        using var refused = await second.GetAsync(VenuesUri, Token);
        refused.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Reports_WithBothPlacesTaken_AreRefusedUntilOneIsFree()
    {
        var subject = Guid.CreateVersion7().ToString();
        using var client = CreateClient(subject, role: Roles.Finance);

        var store = _factory.Services.GetRequiredService<IRateLimitStore>();
        var key = $"{RateLimitPolicies.Reports}:{_organizationId}:{subject}";
        var (first, second) = (Guid.CreateVersion7(), Guid.CreateVersion7());

        foreach (var holder in new[] { first, second })
        {
            (await store.TryEnterAsync(key, holder, 2, TimeSpan.FromMinutes(1), Token))
                .Allowed.ShouldBeTrue();
        }

        using var refused = await client.GetAsync(ReportUri, Token);
        refused.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        refused.Headers.RetryAfter.ShouldNotBeNull();

        store.Leave(key, first);

        // More requests than places, one after another: each has to give its place back.
        for (var i = 0; i < 4; i++)
        {
            using var allowed = await client.GetAsync(ReportUri, Token);
            allowed.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        store.Leave(key, second);
    }

    [Fact]
    public async Task Places_NobodyGaveBack_FreeThemselves()
    {
        var store = _factory.Services.GetRequiredService<IRateLimitStore>();
        var key = $"test:{Guid.CreateVersion7()}";

        // As if the instance holding it had died. Redis keeps this time, so it has to be real.
        (await store.TryEnterAsync(key, Guid.CreateVersion7(), 1, TimeSpan.FromMilliseconds(1), Token))
            .Allowed.ShouldBeTrue();

        var next = new RateLimitDecision(false, 1, 0, TimeSpan.Zero);
        for (var attempt = 0; attempt < 100 && !next.Allowed; attempt++)
        {
            next = await store.TryEnterAsync(
                key, Guid.CreateVersion7(), 1, TimeSpan.FromMinutes(1), Token);
        }

        next.Allowed.ShouldBeTrue();
    }

    [Theory]
    [InlineData("10.0.0.4", "10.0.0.0/24", true)]
    [InlineData("203.0.113.9", "10.0.0.0/24", false)]
    [InlineData("10.0.0.4", null, false)]
    public async Task ForwardedFor_IsBelievedOnlyFromATrustedProxy(
        string connectionAddress,
        string? trustedNetwork,
        bool callersAreToldApart)
    {
        if (trustedNetwork is not null)
        {
            _factory.ConfigurationOverrides["TrustedProxies:Networks:0"] = trustedNetwork;
        }

        await using var behindProxy = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<IStartupFilter>(
                new ConnectionAddressFilter(IPAddress.Parse(connectionAddress)))));

        using var client = behindProxy.CreateClient();

        // Unique per case, because the counters outlive each test in the shared Redis.
        var network = $"2001:db8:{Random.Shared.Next(0x10000):x}:{Random.Shared.Next(0x10000):x}";
        var (first, second) = ($"{network}::1", $"{network}::2");

        // Unauthenticated, so the address is all there is to tell callers apart by.
        for (var i = 0; i < 3; i++)
        {
            (await GetFromAsync(client, first)).ShouldBe(HttpStatusCode.Unauthorized);
        }

        (await GetFromAsync(client, second)).ShouldBe(
            callersAreToldApart ? HttpStatusCode.Unauthorized : HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Limits_ArePartitionedByOrganizationToo()
    {
        // The same subject in two organizations is two callers. Sharing a window would let one
        // tenant's traffic throttle another's.
        using var first = CreateClient(subject: "shared-subject");

        for (var i = 0; i < 4; i++)
        {
            using var _ = await first.GetAsync(VenuesUri, Token);
        }

        using var exhausted = await first.GetAsync(VenuesUri, Token);
        exhausted.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);

        var otherOrganization = _factory.CreateClient();
        otherOrganization.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: Guid.CreateVersion7(),
                roles: [Roles.ProductManager],
                subject: "shared-subject"));

        using var unaffected = await otherOrganization.GetAsync(VenuesUri, Token);
        otherOrganization.Dispose();

        unaffected.StatusCode.ShouldNotBe(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Disabling_TheLimiterStopsItRejecting()
    {
        await using var permissive = new TicketingApiFactory();
        permissive.ConfigurationOverrides["ConnectionStrings:Ticketing"] = _fixture.ConnectionString;
        permissive.ConfigurationOverrides["RateLimiting:Enabled"] = "false";
        permissive.ConfigurationOverrides["RateLimiting:Policies:read:PermitLimit"] = "1";

        using var client = permissive.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: _organizationId,
                roles: [Roles.ProductManager]));

        for (var i = 0; i < 5; i++)
        {
            using var response = await client.GetAsync(VenuesUri, Token);
            response.StatusCode.ShouldNotBe(HttpStatusCode.TooManyRequests);
        }
    }

    [Fact]
    public async Task PaymentWebhooks_AreExemptFromTheAnonymousLimit()
    {
        // A provider bursts well past the anonymous limit after an outage, and a 429 is
        // indistinguishable to it from this service being broken. Signature verification and the
        // inbox's unique index are the real protection on that endpoint.
        await using var tight = new TicketingApiFactory();
        tight.ConfigurationOverrides["ConnectionStrings:Ticketing"] = _fixture.ConnectionString;
        tight.ConfigurationOverrides["RateLimiting:Policies:anonymous:PermitLimit"] = "1";
        tight.ConfigurationOverrides["RateLimiting:Policies:anonymous:WindowSeconds"] = "60";

        using var client = tight.CreateClient();

        for (var i = 0; i < 4; i++)
        {
            using var content = new StringContent(
                "{}",
                System.Text.Encoding.UTF8,
                "application/json");

            using var response = await client.PostAsync(
                new Uri("/api/v1/webhooks/payments/stripe", UriKind.Relative),
                content,
                Token);

            // It refuses the body for want of a valid signature, which is the point: it is
            // reached at all, rather than being throttled before verification.
            response.StatusCode.ShouldNotBe(HttpStatusCode.TooManyRequests);
        }
    }

    private static Uri VenuesUri => new("/api/v1/venues", UriKind.Relative);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Uri ReportUri =>
        new("/api/v1/reports/sales?from=2027-01-01&to=2027-01-02", UriKind.Relative);

    private static async Task<HttpStatusCode> GetFromAsync(HttpClient client, string caller)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, VenuesUri);
        request.Headers.Add("X-Forwarded-For", caller);

        using var response = await client.SendAsync(request, Token);

        return response.StatusCode;
    }

    /// <summary>Gives requests a connection address, which the in-memory server does not.</summary>
    private sealed class ConnectionAddressFilter(IPAddress address) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, following) =>
            {
                context.Connection.RemoteIpAddress = address;

                return following(context);
            });

            next(app);
        };
    }

    private HttpClient CreateClient(
        string? subject = null,
        string? clientId = null,
        string role = Roles.ProductManager)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: _organizationId,
                roles: [role],
                subject: subject ?? Guid.CreateVersion7().ToString(),
                clientId: clientId));

        return client;
    }

    private sealed record ProblemDocument(string? Code, int? Status);
}

/// <summary>
/// That the shipped defaults are the ones spec section 5 specifies.
/// </summary>
/// <remarks>
/// Separate from the behaviour tests because those turn the limits down to stay fast, which means
/// none of them would notice if a default were wrong. This asserts the table itself.
/// </remarks>
[Trait("Category", "Integration")]
public sealed class RateLimitingDefaultsTests
{
    [Theory]
    [InlineData(RateLimitPolicies.Anonymous, 60, 60)]
    [InlineData(RateLimitPolicies.Read, 600, 60)]
    [InlineData(RateLimitPolicies.Cart, 120, 60)]
    [InlineData(RateLimitPolicies.Checkout, 30, 60)]
    [InlineData(RateLimitPolicies.Redeem, 50, 1)]
    public void Defaults_MatchTheSpecTable(string policy, int permitLimit, int windowSeconds)
    {
        var settings = new RateLimitingOptions().Resolve(policy, tier: null);

        settings.ShouldNotBeNull();
        settings.PermitLimit.ShouldBe(permitLimit);
        settings.WindowSeconds.ShouldBe(windowSeconds);
    }

    [Fact]
    public void EveryNamedPolicy_HasADefault()
    {
        var options = new RateLimitingOptions();

        // Startup validation refuses a missing policy, so a name added without a default would
        // stop the host rather than silently leave an endpoint unlimited. This proves the
        // shipped defaults satisfy that check.
        foreach (var policy in RateLimitPolicies.All)
        {
            options.Resolve(policy, tier: null).ShouldNotBeNull(policy);
        }
    }

    [Fact]
    public void ATier_OverridesOnlyThePoliciesItNames()
    {
        var options = new RateLimitingOptions();
        options.Tiers["reseller"] = new Dictionary<string, RateLimitPolicySettings>(
            StringComparer.Ordinal)
        {
            [RateLimitPolicies.Read] = new() { PermitLimit = 6000, WindowSeconds = 60 },
        };

        options.Resolve(RateLimitPolicies.Read, "reseller")!.PermitLimit.ShouldBe(6000);

        // Everything the tier does not mention keeps the default, so a tier only has to state
        // what differs.
        options.Resolve(RateLimitPolicies.Checkout, "reseller")!.PermitLimit.ShouldBe(30);

        // And an unknown tier is not an error: it falls back to the defaults rather than
        // refusing every request from a channel whose tier was deleted from configuration.
        options.Resolve(RateLimitPolicies.Read, "no-such-tier")!.PermitLimit.ShouldBe(600);
    }
}
