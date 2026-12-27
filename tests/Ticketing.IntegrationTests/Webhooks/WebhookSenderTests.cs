using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Polly.Timeout;
using Ticketing.Application.Webhooks;
using Ticketing.Infrastructure.Webhooks;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Webhooks;

/// <summary>What the real sender does when a partner's server misbehaves.</summary>
[Trait("Category", "Integration")]
public sealed class WebhookSenderTests
{
    [Fact]
    public async Task Send_WhenTheAttemptTimesOut_ReportsAFailureInsteadOfThrowing()
    {
        // What the resilience handler throws. Escaping, it would abort everybody's deliveries.
        using var client = new HttpClient(new ThrowingHandler(new TimeoutRejectedException("10s")));
        var sender = new HttpWebhookSender(client, TimeProvider.System);

        var result = await SendAsync(sender, "https://slow.example/hooks");

        result.Accepted.ShouldBeFalse();
        result.StatusCode.ShouldBeNull();
        result.Error.ShouldNotBeNull();
    }

    [Fact]
    public async Task Send_AfterOnePartnersCircuitOpens_StillReachesAnother()
    {
        await using var factory = new TicketingApiFactory();
        await using var scope = factory.Services.CreateAsyncScope();
        var sender = scope.ServiceProvider.GetRequiredService<IWebhookSender>();

        var broken = $"http://127.0.0.1:{UnusedPort()}/hooks";
        WebhookSendResult last = new(true, null, null);

        for (var i = 0; i < 20; i++)
        {
            last = await SendAsync(sender, broken);
            last.Accepted.ShouldBeFalse();
        }

        last.Error.ShouldNotBeNull();
        last.Error.ShouldContain("circuit", Case.Insensitive, "or this test proves nothing");

        await using var healthy = await StartSubscriberAsync();

        (await SendAsync(sender, healthy.Urls.Single() + "/hooks")).Accepted.ShouldBeTrue();
    }

    private static Task<WebhookSendResult> SendAsync(IWebhookSender sender, string url) =>
        sender.SendAsync(
            url,
            Guid.CreateVersion7(),
            "order.confirmed",
            "{}",
            "secret",
            TestContext.Current.CancellationToken);

    private static int UnusedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<WebApplication> StartSubscriberAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        var app = builder.Build();
        app.Run(context =>
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;

            return Task.CompletedTask;
        });

        await app.StartAsync(TestContext.Current.CancellationToken);

        return app;
    }

    private sealed class ThrowingHandler(Exception exception) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(exception);
    }
}
