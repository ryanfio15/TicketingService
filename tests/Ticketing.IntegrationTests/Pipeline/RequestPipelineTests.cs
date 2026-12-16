using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Api.Middleware;

namespace Ticketing.IntegrationTests.Pipeline;

[Trait("Category", "Integration")]
public sealed class RequestPipelineTests(WebApplicationFactory<Program> factory)
    : IClassFixture<WebApplicationFactory<Program>>
{
    [Fact]
    public async Task EveryResponse_CarriesACorrelationIdHeader()
    {
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            new Uri("/does-not-exist", UriKind.Relative),
            TestContext.Current.CancellationToken);

        response.Headers.TryGetValues(CorrelationIdMiddleware.HeaderName, out var values).ShouldBeTrue();
        values!.Single().ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task SuppliedCorrelationId_IsEchoedBack()
    {
        // Lets a client tie its own logs to ours across a request boundary.
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/does-not-exist");
        request.Headers.Add(CorrelationIdMiddleware.HeaderName, "client-supplied-123");

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.Headers.GetValues(CorrelationIdMiddleware.HeaderName)
            .Single().ShouldBe("client-supplied-123");
    }

    [Theory]
    [InlineData("has spaces")]
    [InlineData("injected\nlog line")]
    [InlineData("<script>alert(1)</script>")]
    public async Task MaliciousCorrelationId_IsRejectedAndReplaced(string supplied)
    {
        // A caller-supplied value lands in log lines and a response header, so it must not be
        // able to forge a log entry or split a header.
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/does-not-exist");
        request.Headers.TryAddWithoutValidation(CorrelationIdMiddleware.HeaderName, supplied);

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        var echoed = response.Headers.GetValues(CorrelationIdMiddleware.HeaderName).Single();
        echoed.ShouldNotBe(supplied);
        echoed.ShouldNotContain("\n");
        echoed.ShouldNotContain("<");
    }

    [Fact]
    public async Task OverlongCorrelationId_IsRejected()
    {
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/does-not-exist");
        request.Headers.TryAddWithoutValidation(CorrelationIdMiddleware.HeaderName, new string('a', 500));

        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.Headers.GetValues(CorrelationIdMiddleware.HeaderName)
            .Single().Length.ShouldBeLessThanOrEqualTo(128);
    }

    [Fact]
    public async Task UnhandledException_ReturnsProblemDetailsWithoutLeakingTheException()
    {
        // The handler must never surface a stack trace or an exception message: those carry
        // connection strings, SQL and internal paths.
        using var client = factory
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
                services.AddControllers().AddApplicationPart(typeof(ThrowingController).Assembly)))
            .CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var response = await client.GetAsync(
            new Uri("/test-only/throw", UriKind.Relative),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        body.ShouldNotContain("SuperSecretConnectionString");
        body.ShouldNotContain("ThrowingController");
        body.ShouldNotContain("at Ticketing.");

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        root.GetProperty("status").GetInt32().ShouldBe(500);
        root.GetProperty("code").GetString().ShouldBe("INTERNAL_ERROR");
        root.GetProperty("traceId").GetString().ShouldNotBeNullOrWhiteSpace();
        root.GetProperty("title").GetString().ShouldNotBeNullOrWhiteSpace();
    }
}
