using System.Net;
using System.Net.Http.Headers;
using Ticketing.Api.Authentication;
using Ticketing.Api.RateLimiting;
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

    private HttpClient CreateClient(string? subject = null)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: _organizationId,
                roles: [Roles.ProductManager],
                subject: subject ?? Guid.CreateVersion7().ToString()));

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
