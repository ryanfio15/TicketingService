using Microsoft.AspNetCore.Mvc.Testing;

namespace Ticketing.IntegrationTests;

/// <summary>
/// Proves the real API host boots through WebApplicationFactory. The shared Testcontainers
/// fixture (SQL Server, Redis) is introduced in M1 step 4; this test needs no containers.
/// </summary>
public sealed class ApiHostTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public ApiHostTests(WebApplicationFactory<Program> factory) => _factory = factory;

    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApiHost_Starts_AndServesRequests()
    {
        using var client = _factory.CreateClient();

        // No endpoints are mapped yet, so 404 is the correct answer. What matters is that the
        // host built and handled the request rather than throwing at startup.
        using var response = await client.GetAsync(new Uri("/", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(System.Net.HttpStatusCode.NotFound);
    }
}
