using System.Net;
using System.Text.Json;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Api;

[Trait("Category", "Integration")]
public sealed class OpenApiTests : IClassFixture<TicketingApiFactory>
{
    private readonly TicketingApiFactory _factory;

    public OpenApiTests(TicketingApiFactory factory) => _factory = factory;

    [Fact]
    public async Task OpenApiDocument_IsServedAndWellFormed()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync(
            new Uri("/openapi/v1.json", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;

        root.GetProperty("openapi").GetString().ShouldStartWith("3.");
        root.GetProperty("info").GetProperty("title").GetString().ShouldBe("Ticketing Core API");
    }

    [Fact]
    public async Task OpenApiDocument_DocumentsTheAuthenticatedEndpoint()
    {
        using var client = _factory.CreateClient();
        var body = await client.GetStringAsync(
            new Uri("/openapi/v1.json", UriKind.Relative), TestContext.Current.CancellationToken);

        using var document = JsonDocument.Parse(body);

        document.RootElement.GetProperty("paths")
            .EnumerateObject()
            .Select(p => p.Name)
            .ShouldContain("/api/v1/whoami");
    }

    [Fact]
    public async Task OpenApiDocument_DeclaresBothSecuritySchemes()
    {
        // Spec section 4: partners generate SDKs from this document, so both schemes must be
        // described rather than communicated out of band.
        using var client = _factory.CreateClient();
        var body = await client.GetStringAsync(
            new Uri("/openapi/v1.json", UriKind.Relative), TestContext.Current.CancellationToken);

        using var document = JsonDocument.Parse(body);
        var schemes = document.RootElement
            .GetProperty("components")
            .GetProperty("securitySchemes");

        schemes.TryGetProperty("bearerAuth", out _).ShouldBeTrue();
        schemes.TryGetProperty("partnerApiKey", out _).ShouldBeTrue();
    }

    [Fact]
    public async Task OpenApiDocument_IncludesXmlDocumentedResponses()
    {
        using var client = _factory.CreateClient();
        var body = await client.GetStringAsync(
            new Uri("/openapi/v1.json", UriKind.Relative), TestContext.Current.CancellationToken);

        using var document = JsonDocument.Parse(body);
        var responses = document.RootElement
            .GetProperty("paths")
            .GetProperty("/api/v1/whoami")
            .GetProperty("get")
            .GetProperty("responses");

        responses.TryGetProperty("200", out _).ShouldBeTrue();
        responses.TryGetProperty("401", out _).ShouldBeTrue();
    }
}

/// <remarks>
/// In <see cref="DatabaseCollection"/> despite needing no database. xUnit runs collections in
/// parallel and the tests inside one serially, so without this these run alongside
/// <c>RedemptionConcurrencyTests</c>, which starts a thousand scanning tasks at once. The
/// readiness request then never gets a thread: it failed at exactly the 4-minute test deadline,
/// twice, while passing in 13 seconds on its own, with Redis reporting timeouts "in the backlog"
/// — the signature of thread-pool starvation rather than of anything being unhealthy.
///
/// Capping each check at two seconds (see <c>HealthCheckExtensions</c>) is worth having on its
/// own merits but does not help here, because the time was never being spent inside a check.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class HealthCheckTests
{
    [Fact]
    public async Task Liveness_IsHealthy_EvenWhenEveryDependencyIsUnreachable()
    {
        // If liveness checked dependencies, a brief database blip would make the
        // orchestrator kill healthy instances and turn an outage into a restart storm.
        await using var factory = new TicketingApiFactory();
        PointAtUnreachableDependencies(factory);

        using var client = factory.CreateClient();
        using var response = await client.GetAsync(
            new Uri("/health/live", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var document = JsonDocument.Parse(body);
        document.RootElement.GetProperty("status").GetString().ShouldBe("Healthy");
        document.RootElement.GetProperty("checks").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task Readiness_IsUnhealthy_WhenDependenciesAreUnreachable()
    {
        // The load balancer uses this to take the instance out of rotation.
        await using var factory = new TicketingApiFactory();
        PointAtUnreachableDependencies(factory);

        using var client = factory.CreateClient();
        using var response = await client.GetAsync(
            new Uri("/health/ready", UriKind.Relative), TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task Readiness_DoesNotLeakDependencyCredentials()
    {
        // A failing dependency's exception text can contain the connection string.
        await using var factory = new TicketingApiFactory();
        PointAtUnreachableDependencies(factory);

        using var client = factory.CreateClient();
        using var response = await client.GetAsync(
            new Uri("/health/ready", UriKind.Relative), TestContext.Current.CancellationToken);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        body.ShouldNotContain("hunter2");
        body.ShouldNotContain("Password");
    }

    private static void PointAtUnreachableDependencies(TicketingApiFactory factory)
    {
        // Port 1 is reserved and nothing listens on it, so each check fails fast.
        factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] =
            "Server=127.0.0.1,1;Database=Ticketing;User Id=sa;Password=hunter2;TrustServerCertificate=True;Encrypt=False;Connect Timeout=1";
        factory.ConfigurationOverrides["ConnectionStrings:Redis"] =
            "127.0.0.1:1,connectTimeout=300,abortConnect=false";
        factory.ConfigurationOverrides["ConnectionStrings:RabbitMq"] =
            "amqp://ticketing:hunter2@127.0.0.1:1";
    }
}
