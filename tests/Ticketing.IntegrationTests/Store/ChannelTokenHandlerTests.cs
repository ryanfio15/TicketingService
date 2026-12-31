extern alias store;

using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using store::Ticketing.Store.Services;

namespace Ticketing.IntegrationTests.Store;

/// <summary>
/// The storefront's channel token: fetched once, reused, and renewed before it expires.
/// </summary>
/// <remarks>
/// <para>
/// This is the one piece of behaviour in <c>Ticketing.Store</c> that can be wrong in a way nothing
/// else notices. A handler that fetched a token per request would work perfectly in development
/// and would send one token request per concurrent visitor to the identity provider at an
/// on-sale — the moment it can least afford them.
/// </para>
/// <para>
/// No containers and no network: a fake inner handler stands in for Keycloak and
/// <c>FakeTimeProvider</c> for the clock, which is exactly the substitution ADR 0007 allows.
/// </para>
/// </remarks>
[Trait("Category", "Integration")]
public sealed class ChannelTokenHandlerTests
{
    [Fact]
    public async Task Send_ManyTimes_FetchesTheTokenOnce()
    {
        var provider = new CountingTokenEndpoint(expiresIn: 300);
        using var client = Build(provider, out var clock);

        for (var i = 0; i < 5; i++)
        {
            using var response = await client.GetAsync(
                new Uri("api/v1/catalog/products", UriKind.Relative),
                TestContext.Current.CancellationToken);

            response.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        provider.TokenRequests.ShouldBe(1);
        provider.LastBearer.ShouldBe("token-1");
    }

    [Fact]
    public async Task Send_WhenTheTokenIsNearlyExpired_FetchesAFreshOne()
    {
        // Renewed a minute early on purpose: a token that expires between the check and the API
        // reading it would surface as a 401 on a page a visitor is looking at.
        var provider = new CountingTokenEndpoint(expiresIn: 300);
        using var client = Build(provider, out var clock);

        using (var first = await client.GetAsync(
            new Uri("api/v1/catalog/products", UriKind.Relative),
            TestContext.Current.CancellationToken))
        {
            first.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        clock.Advance(TimeSpan.FromSeconds(250));

        using (var second = await client.GetAsync(
            new Uri("api/v1/catalog/products", UriKind.Relative),
            TestContext.Current.CancellationToken))
        {
            second.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        provider.TokenRequests.ShouldBe(2);
        provider.LastBearer.ShouldBe("token-2");
    }

    [Fact]
    public async Task Send_FromManyCallersAtOnce_FetchesTheTokenOnce()
    {
        // The on-sale case: a cold storefront taking many requests at the same instant.
        var provider = new CountingTokenEndpoint(expiresIn: 300);
        using var client = Build(provider, out _);

        var calls = Enumerable
            .Range(0, 20)
            .Select(_ => client.GetAsync(
                new Uri("api/v1/catalog/products", UriKind.Relative),
                TestContext.Current.CancellationToken))
            .ToArray();

        var responses = await Task.WhenAll(calls);

        foreach (var response in responses)
        {
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            response.Dispose();
        }

        provider.TokenRequests.ShouldBe(1);
    }

    private static HttpClient Build(CountingTokenEndpoint provider, out FakeTimeProvider clock)
    {
        clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero));

        var options = Options.Create(new StoreOptions
        {
            ApiBaseAddress = "http://api.test",
            Authority = "http://identity.test/realms/ticketing",
            ClientId = "ticketing-web-store",
            ClientSecret = "not-a-real-secret",
        });

        // The handler's own client, pointed at the fake identity provider.
        var tokenClient = new HttpClient(provider)
        {
            BaseAddress = new Uri("http://identity.test/realms/ticketing/"),
        };

        var handler = new ChannelTokenHandler(
            tokenClient, options, clock, NullLogger<ChannelTokenHandler>.Instance)
        {
            InnerHandler = provider,
        };

        return new HttpClient(handler) { BaseAddress = new Uri("http://api.test/") };
    }

    /// <summary>
    /// Stands in for both Keycloak and the API: answers a token at the token endpoint, and 200 at
    /// anything else while recording the bearer it was sent.
    /// </summary>
    private sealed class CountingTokenEndpoint(int expiresIn) : HttpMessageHandler
    {
        private int _tokenRequests;

        public int TokenRequests => Volatile.Read(ref _tokenRequests);

        public string? LastBearer { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/token", StringComparison.Ordinal))
            {
                var issued = Interlocked.Increment(ref _tokenRequests);

                // A real token endpoint is not instant, which is what makes the concurrent case
                // worth asserting: without the gate, every caller arrives here before the first
                // one has answered.
                await Task.Delay(10, cancellationToken).ConfigureAwait(false);

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new
                    {
                        access_token = $"token-{issued}",
                        expires_in = expiresIn,
                    }),
                };
            }

            LastBearer = request.Headers.Authorization?.Parameter;

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { items = Array.Empty<object>(), nextCursor = (string?)null }),
            };
        }
    }
}
