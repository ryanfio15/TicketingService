using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Ticketing.Api.Authentication;
using Ticketing.Application.Partners;
using Ticketing.Application.Webhooks;
using Ticketing.Contracts;
using Ticketing.Domain.Channels;
using Ticketing.Domain.Messaging;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Webhooks;
using Ticketing.Infrastructure.Webhooks;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Webhooks;

/// <summary>
/// Outbound webhooks: fan-out, signing, retry, dead-lettering and replay (spec section 8).
/// </summary>
/// <remarks>
/// The fan-out and dispatch passes are driven by resolving the services and calling them, which
/// is exactly what the worker's loop does. That lets the backoff be asserted by advancing a
/// <see cref="FakeTimeProvider"/> rather than sleeping — CLAUDE.md forbids waiting on a real
/// clock for expiry, and a 24-hour retry window makes that advice load-bearing rather than
/// stylistic.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class WebhookDeliveryFlowTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2027, 4, 1, 9, 0, 0, TimeSpan.Zero));
    private readonly Guid _organizationId = Guid.CreateVersion7();

    private Guid _partnerId;
    private Guid _channelId;

    public WebhookDeliveryFlowTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
        _factory = new TicketingApiFactory { Clock = _clock };
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
        _factory.ConfigurationOverrides["Webhooks:Sender"] = "fake";
    }

    public async ValueTask InitializeAsync()
    {
        FakeWebhookSender.Reset();
        await ClearDeliveriesAsync();

        using var admin = CreateClient(Roles.OrgAdmin);
        _partnerId = await CreateSubscribedPartnerAsync(admin);
        _channelId = await CreateChannelForAsync(_partnerId);
    }

    /// <summary>
    /// Leaves nothing owed from an earlier test before this one starts.
    /// </summary>
    /// <remarks>
    /// Both passes are cross-tenant by design — the worker runs them for every organization at
    /// once — and the fixture database is shared across the collection, so an earlier test's rows
    /// land in this one's batch counters. M5 hit the same thing with slot cancellation and solved
    /// it with a targeted entry point; there is no equivalent here, because "deliver everything
    /// that is due" is the whole job.
    ///
    /// Both halves are needed, and the second was found by a failing count rather than by
    /// reasoning: deleting the deliveries is not enough, because
    /// <see cref="FanOut_RunTwice_DoesNotDuplicateADelivery"/> deliberately clears its own
    /// watermark, so the next test's fan-out pass would pick that event up again and create a
    /// delivery for the earlier test's partner, which still exists and still has a webhook.
    /// Marking every existing event as already fanned out is what makes a count of 1 mean 1.
    /// </remarks>
    private async Task ClearDeliveriesAsync()
    {
        await using var context = _fixture.CreateContext(Tenant());

        await context.Database.ExecuteSqlRawAsync("DELETE FROM WebhookDeliveries", Token);

        await context.Database.ExecuteSqlRawAsync(
            "UPDATE OutboxMessages SET WebhooksFannedOutAt = SYSUTCDATETIME() "
            + "WHERE WebhooksFannedOutAt IS NULL",
            Token);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task FanOut_CreatesOneDeliveryPerSubscriber()
    {
        await QueueEventAsync(WebhookEventTypes.OrderConfirmed, """{"orderId":"1"}""");

        var batch = await FanOutAsync();

        batch.DeliveriesCreated.ShouldBe(1);

        await using var context = _fixture.CreateContext(Tenant());
        var delivery = await context.WebhookDeliveries.AsNoTracking()
            .SingleAsync(d => d.PartnerId == _partnerId, Token);

        delivery.Status.ShouldBe(WebhookDeliveryStatus.Pending);
        delivery.EventType.ShouldBe(WebhookEventTypes.OrderConfirmed);
    }

    [Fact]
    public async Task FanOut_OfOnePartnersSale_IsNotSentToAnotherPartner()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var competitorId = await CreateSubscribedPartnerAsync(admin);
        await CreateChannelForAsync(competitorId);

        await QueueEventAsync(WebhookEventTypes.OrderConfirmed, """{"orderId":"1"}""");

        (await FanOutAsync()).DeliveriesCreated.ShouldBe(1);

        await using var context = _fixture.CreateContext(Tenant());
        var delivery = await context.WebhookDeliveries.AsNoTracking().SingleAsync(Token);
        delivery.PartnerId.ShouldBe(_partnerId);
    }

    [Fact]
    public async Task FanOut_OfADirectSale_IsSentToNobody()
    {
        await QueueEventAsync(
            WebhookEventTypes.OrderConfirmed,
            """{"orderId":"1"}""",
            EventAudience.Sale(channelId: null));

        var batch = await FanOutAsync();

        batch.EventsConsidered.ShouldBe(1, "it is considered once and then left alone");
        batch.DeliveriesCreated.ShouldBe(0);
    }

    [Fact]
    public async Task FanOut_OfASlotEvent_ReachesOnlyPartnersThatSoldTheSlot()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        var sellerId = await CreateSubscribedPartnerAsync(admin);
        var sellerChannelId = await CreateChannelForAsync(sellerId);

        var slotId = Guid.CreateVersion7();
        await RecordSaleAsync(sellerChannelId, slotId);
        await RecordSaleAsync(_channelId, slotId: Guid.CreateVersion7());

        await QueueEventAsync(
            WebhookEventTypes.SlotCancelled,
            """{"slotId":"1"}""",
            EventAudience.SellersOf(slotId));

        (await FanOutAsync()).DeliveriesCreated.ShouldBe(1);

        await using var context = _fixture.CreateContext(Tenant());
        var delivery = await context.WebhookDeliveries.AsNoTracking().SingleAsync(Token);
        delivery.PartnerId.ShouldBe(sellerId);
    }

    [Fact]
    public async Task FanOut_IgnoresEventsSubscribersDoNotReceive()
    {
        // The outbox is this system's internal log. Publishing it wholesale would turn every
        // internal event name into a public contract.
        await QueueEventAsync("payment.intent.created", """{"internal":true}""");

        var batch = await FanOutAsync();

        batch.EventsConsidered.ShouldBe(0);
        batch.DeliveriesCreated.ShouldBe(0);
    }

    [Fact]
    public async Task FanOut_RunTwice_DoesNotDuplicateADelivery()
    {
        await QueueEventAsync(WebhookEventTypes.OrderConfirmed, """{"orderId":"1"}""");

        await FanOutAsync();

        // The rows are there and the event reads as not fanned out. A new event in the same batch
        // must still get through.
        await ClearFanOutWatermarkAsync();
        await QueueEventAsync(WebhookEventTypes.OrderConfirmed, """{"orderId":"2"}""");

        var second = await FanOutAsync();
        second.DeliveriesCreated.ShouldBe(1);

        await using var context = _fixture.CreateContext(Tenant());
        var count = await context.WebhookDeliveries.AsNoTracking()
            .CountAsync(d => d.PartnerId == _partnerId, Token);

        count.ShouldBe(2);
    }

    [Fact]
    public async Task FanOut_SkipsASuspendedPartner()
    {
        using var admin = CreateClient(Roles.OrgAdmin);
        using var suspend = await admin.PostAsync(
            new Uri($"/api/v1/partners/{_partnerId}/suspend", UriKind.Relative),
            content: null,
            Token);

        suspend.StatusCode.ShouldBe(HttpStatusCode.OK);

        await QueueEventAsync(WebhookEventTypes.OrderConfirmed, """{"orderId":"1"}""");

        // A suspended reseller is one the organization has deliberately stopped dealing with;
        // continuing to post them order data would be surprising at best.
        var batch = await FanOutAsync();
        batch.DeliveriesCreated.ShouldBe(0);
    }

    [Fact]
    public async Task Dispatch_DeliversAndSignsWithTheSubscribersSecret()
    {
        var secret = await WebhookSecretAsync();
        await QueueEventAsync(WebhookEventTypes.OrderConfirmed, """{"orderId":"1"}""");
        await FanOutAsync();

        var batch = await DispatchAsync();

        batch.Delivered.ShouldBe(1);

        var sent = FakeWebhookSender.Sent.ShouldHaveSingleItem();
        sent.EventType.ShouldBe(WebhookEventTypes.OrderConfirmed);
        sent.Payload.ShouldBe("""{"orderId":"1"}""");

        // The secret has to come back out of the encrypted column, or deliveries are unsignable.
        sent.Secret.ShouldBe(secret);

        await using var context = _fixture.CreateContext(Tenant());
        var delivery = await context.WebhookDeliveries.AsNoTracking()
            .SingleAsync(d => d.PartnerId == _partnerId, Token);

        delivery.Status.ShouldBe(WebhookDeliveryStatus.Delivered);
        delivery.DeliveredAt.ShouldBe(_clock.GetUtcNow());
        delivery.NextAttemptAt.ShouldBeNull();
    }

    [Fact]
    public async Task Dispatch_SendsToAPartnerInParallel_UpToItsCap()
    {
        await QueueEventsAsync(10, _channelId);
        await FanOutAsync();

        // Answers nobody until the cap is reached, so sending one at a time would never finish.
        var sender = new RecordingSender();
        var release = new TaskCompletionSource();
        sender.OnSend = async (_, cancellationToken) =>
        {
            if (sender.InFlight == 4)
            {
                release.TrySetResult();
            }

            await release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);

            return new WebhookSendResult(true, 200, null);
        };

        var batch = await DispatchAsync(
            sender, new WebhookDispatchLimits(100, 100, Concurrency: 50, PartnerConcurrency: 4));

        batch.Delivered.ShouldBe(10);
        sender.MostInFlight.ShouldBe(4);

        await using var context = _fixture.CreateContext(Tenant());
        (await context.WebhookDeliveries.AsNoTracking()
            .CountAsync(d => d.Status == WebhookDeliveryStatus.Delivered, Token)).ShouldBe(10);
    }

    [Fact]
    public async Task Dispatch_WhenOnePartnerDoesNotAnswer_StillDeliversToTheOthers()
    {
        const string DeadUrl = "https://dead.example/hooks";

        using var admin = CreateClient(Roles.OrgAdmin);
        var deadId = await CreateSubscribedPartnerAsync(admin, DeadUrl);
        var deadChannelId = await CreateChannelForAsync(deadId);

        // The dead partner's queue is older and longer than a whole batch.
        await QueueEventsAsync(30, deadChannelId);
        await FanOutAsync();
        _clock.Advance(TimeSpan.FromSeconds(1));
        await QueueEventsAsync(5, _channelId);
        await FanOutAsync();

        var sender = new RecordingSender
        {
            OnSend = (url, _) => Task.FromResult(url == DeadUrl
                ? new WebhookSendResult(false, null, "timed out")
                : new WebhookSendResult(true, 200, null)),
        };

        var batch = await DispatchAsync(
            sender, new WebhookDispatchLimits(20, 10, Concurrency: 50, PartnerConcurrency: 1));

        batch.Delivered.ShouldBe(5);
        batch.Failed.ShouldBe(1, "one timeout is enough to leave the partner until next time");

        await using var context = _fixture.CreateContext(Tenant());
        (await context.WebhookDeliveries.AsNoTracking()
            .CountAsync(d => d.PartnerId == deadId && d.AttemptCount == 0, Token)).ShouldBe(29);
    }

    [Fact]
    public async Task Dispatch_SendsTheDeliverysOwnEventId()
    {
        await QueueEventAsync(WebhookEventTypes.OrderConfirmed, """{"orderId":"1"}""");
        await FanOutAsync();
        await DispatchAsync();

        await using var context = _fixture.CreateContext(Tenant());
        var delivery = await context.WebhookDeliveries.AsNoTracking()
            .SingleAsync(d => d.PartnerId == _partnerId, Token);

        // Spec section 8: receivers deduplicate on the delivery's event id. Sending the outbox
        // message's id instead would make two subscribers' copies indistinguishable from a retry.
        FakeWebhookSender.Sent.ShouldHaveSingleItem().EventId.ShouldBe(delivery.Id);
        delivery.OutboxMessageId.ShouldNotBe(delivery.Id);
    }

    [Fact]
    public async Task Dispatch_AFailedAttempt_IsRetriedLaterRatherThanLost()
    {
        FakeWebhookSender.FailNext(1);

        await QueueEventAsync(WebhookEventTypes.OrderConfirmed, """{"orderId":"1"}""");
        await FanOutAsync();

        var first = await DispatchAsync();
        first.Failed.ShouldBe(1);
        first.Delivered.ShouldBe(0);

        await using (var context = _fixture.CreateContext(Tenant()))
        {
            var delivery = await context.WebhookDeliveries.AsNoTracking()
                .SingleAsync(d => d.PartnerId == _partnerId, Token);

            delivery.Status.ShouldBe(WebhookDeliveryStatus.Pending);
            delivery.AttemptCount.ShouldBe(1);
            delivery.LastError.ShouldNotBeNull();

            // Backed off rather than retried immediately, or a dead endpoint would be hammered.
            delivery.NextAttemptAt!.Value.ShouldBeGreaterThan(_clock.GetUtcNow());
        }

        // Nothing is due yet, so a pass now must not touch it.
        (await DispatchAsync()).Attempted.ShouldBe(0);

        // Once the backoff elapses it goes out, and succeeds this time.
        _clock.Advance(TimeSpan.FromMinutes(5));

        var second = await DispatchAsync();
        second.Delivered.ShouldBe(1);
    }

    [Fact]
    public async Task Dispatch_AfterTheRetryWindow_DeadLettersForAnAdmin()
    {
        FakeWebhookSender.FailEverything();

        await QueueEventAsync(WebhookEventTypes.OrderConfirmed, """{"orderId":"1"}""");
        await FanOutAsync();

        // One attempt now, then one past the 24-hour window. The window is measured from the
        // delivery's creation rather than counted in attempts, so this is what exhausts it.
        await DispatchAsync();

        _clock.Advance(TimeSpan.FromHours(WebhookDelivery.RetryWindowHours + 1));

        var batch = await DispatchAsync();
        batch.DeadLettered.ShouldBe(1);

        await using var context = _fixture.CreateContext(Tenant());
        var delivery = await context.WebhookDeliveries.AsNoTracking()
            .SingleAsync(d => d.PartnerId == _partnerId, Token);

        delivery.Status.ShouldBe(WebhookDeliveryStatus.DeadLettered);
        delivery.NextAttemptAt.ShouldBeNull("a dead-lettered delivery must stop being picked up");
    }

    [Fact]
    public async Task DeadLetters_AreListedAndCanBeReplayed()
    {
        FakeWebhookSender.FailEverything();

        await QueueEventAsync(WebhookEventTypes.OrderConfirmed, """{"orderId":"1"}""");
        await FanOutAsync();
        await DispatchAsync();

        _clock.Advance(TimeSpan.FromHours(WebhookDelivery.RetryWindowHours + 1));
        await DispatchAsync();

        using var admin = CreateClient(Roles.OrgAdmin);

        var deadLettered = await admin.GetTicketingJsonAsync<List<WebhookDeliveryResponse>>(
            new Uri(
                $"/api/v1/partners/{_partnerId}/webhook/deliveries?status=DeadLettered",
                UriKind.Relative),
            Token);

        var failed = deadLettered.ShouldHaveSingleItem();
        failed.Status.ShouldBe(WebhookDeliveryStatus.DeadLettered);
        failed.LastError.ShouldNotBeNull();

        // The admin fixes the endpoint and replays.
        FakeWebhookSender.Reset();

        using var replay = await admin.PostAsync(
            new Uri(
                $"/api/v1/partners/{_partnerId}/webhook/deliveries/{failed.Id}/replay",
                UriKind.Relative),
            content: null,
            Token);

        replay.StatusCode.ShouldBe(HttpStatusCode.OK);

        var requeued = await replay.Content
            .ReadTicketingJsonAsync<WebhookDeliveryResponse>(Token);

        requeued!.Status.ShouldBe(WebhookDeliveryStatus.Pending);

        // And it actually goes out on the next pass.
        (await DispatchAsync()).Delivered.ShouldBe(1);
    }

    [Fact]
    public async Task Replay_OfADeliveredDelivery_IsRefused()
    {
        await QueueEventAsync(WebhookEventTypes.OrderConfirmed, """{"orderId":"1"}""");
        await FanOutAsync();
        await DispatchAsync();

        await using var context = _fixture.CreateContext(Tenant());
        var delivery = await context.WebhookDeliveries.AsNoTracking()
            .SingleAsync(d => d.PartnerId == _partnerId, Token);

        using var admin = CreateClient(Roles.OrgAdmin);

        // It would send a duplicate nobody asked for.
        using var response = await admin.PostAsync(
            new Uri(
                $"/api/v1/partners/{_partnerId}/webhook/deliveries/{delivery.Id}/replay",
                UriKind.Relative),
            content: null,
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe(WebhookErrors.NotReplayable.Code);
    }

    [Fact]
    public async Task Deliveries_ForAnotherOrganizationsPartner_AreNotFound()
    {
        using var stranger = _factory.CreateClient();
        stranger.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: Guid.CreateVersion7(),
                roles: [Roles.OrgAdmin]));

        using var response = await stranger.GetAsync(
            new Uri($"/api/v1/partners/{_partnerId}/webhook/deliveries", UriKind.Relative),
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private TestTenantContext Tenant() => new() { OrganizationId = _organizationId };

    private HttpClient CreateClient(string role)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(organizationId: _organizationId, roles: [role]));

        return client;
    }

    private async Task<WebhookFanOutBatch> FanOutAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();

        return await scope.ServiceProvider
            .GetRequiredService<WebhookFanOutService>()
            .FanOutAsync(100, Token);
    }

    private async Task<WebhookDispatchBatch> DispatchAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();

        return await scope.ServiceProvider
            .GetRequiredService<WebhookDispatchService>()
            .DispatchAsync(new WebhookDispatchLimits(25, 25, 10, 5), Token);
    }

    private async Task<WebhookDispatchBatch> DispatchAsync(
        IWebhookSender sender,
        WebhookDispatchLimits limits)
    {
        await using var scope = _factory.Services.CreateAsyncScope();

        return await ActivatorUtilities
            .CreateInstance<WebhookDispatchService>(scope.ServiceProvider, sender)
            .DispatchAsync(limits, Token);
    }

    private async Task QueueEventsAsync(int count, Guid channelId)
    {
        for (var i = 0; i < count; i++)
        {
            await QueueEventAsync(
                WebhookEventTypes.OrderConfirmed,
                $$"""{"orderId":"{{i}}"}""",
                EventAudience.Sale(channelId));
        }
    }

    /// <summary>Queues an event, by default about a sale through this partner's channel.</summary>
    private async Task QueueEventAsync(
        string type,
        string payload,
        EventAudience? audience = null)
    {
        await using var context = _fixture.CreateContext(Tenant());

        var message = OutboxMessage
            .Queue(
                _organizationId,
                type,
                payload,
                _clock.GetUtcNow(),
                audience ?? EventAudience.Sale(_channelId))
            .Value;

        context.OutboxMessages.Add(message);
        await context.SaveChangesAsync(Token);
    }

    private async Task<Guid> CreateChannelForAsync(Guid partnerId)
    {
        await using var context = _fixture.CreateContext(Tenant());

        var channel = Channel.Create(
            _organizationId,
            "Reseller",
            $"P{Guid.NewGuid():N}"[..12],
            ChannelType.Partner,
            ChannelPaymentMode.Collected,
            ChannelCatalogMode.AllProducts).Value;

        channel.AssignToPartner(partnerId).IsSuccess.ShouldBeTrue();
        context.Channels.Add(channel);
        await context.SaveChangesAsync(Token);

        return channel.Id;
    }

    private async Task RecordSaleAsync(Guid channelId, Guid slotId)
    {
        await using var context = _fixture.CreateContext(Tenant());
        var now = _clock.GetUtcNow();

        var line = OrderLine.Freeze(
            slotId, Guid.CreateVersion7(), Guid.CreateVersion7(), 1, 25m, 25m, "USD", "[]").Value;
        var order = Order.Create(
            _organizationId, Guid.CreateVersion7(), channelId, null, "USD", [line], now).Value;

        order.Confirm(now).IsSuccess.ShouldBeTrue();
        context.Orders.Add(order);
        await context.SaveChangesAsync(Token);
    }

    /// <summary>Pretends the fan-out crashed after inserting but before recording.</summary>
    private async Task ClearFanOutWatermarkAsync()
    {
        await using var context = _fixture.CreateContext(Tenant());

        await context.Database.ExecuteSqlAsync(
            $"UPDATE OutboxMessages SET WebhooksFannedOutAt = NULL WHERE OrganizationId = {_organizationId}",
            Token);
    }

    private static async Task<Guid> CreateSubscribedPartnerAsync(
        HttpClient admin,
        string url = "https://reseller.example/hooks")
    {
        using var created = await admin.PostAsJsonAsync(
            "/api/v1/partners",
            new CreatePartnerRequest(
                "Reseller Ltd",
                "ops@reseller.example",
                null,
                ChannelPaymentMode.Collected,
                10m),
            Token);

        created.StatusCode.ShouldBe(HttpStatusCode.Created);

        var partner = await created.Content.ReadTicketingJsonAsync<PartnerResponse>(Token);

        using var webhook = await admin.PutAsJsonAsync(
            $"/api/v1/partners/{partner!.Id}/webhook",
            new RegisterWebhookRequest(url, null),
            Token);

        webhook.StatusCode.ShouldBe(HttpStatusCode.OK);

        return partner.Id;
    }

    private async Task<string> WebhookSecretAsync()
    {
        using var admin = CreateClient(Roles.OrgAdmin);

        // Re-registering returns the secret again, which is the only way to learn it.
        using var response = await admin.PutAsJsonAsync(
            $"/api/v1/partners/{_partnerId}/webhook",
            new RegisterWebhookRequest("https://reseller.example/hooks", null),
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var registered = await response.Content
            .ReadTicketingJsonAsync<RegisteredWebhookResponse>(Token);

        return registered!.Secret;
    }

    /// <summary>A subscriber that answers as the test says, and counts what overlaps.</summary>
    private sealed class RecordingSender : IWebhookSender
    {
        private int _inFlight;
        private int _mostInFlight;

        public int InFlight => Volatile.Read(ref _inFlight);

        public int MostInFlight => Volatile.Read(ref _mostInFlight);

        public Func<string, CancellationToken, Task<WebhookSendResult>> OnSend { get; set; } =
            (_, _) => Task.FromResult(new WebhookSendResult(true, 200, null));

        public async Task<WebhookSendResult> SendAsync(
            string url,
            Guid eventId,
            string eventType,
            string payload,
            string secret,
            CancellationToken cancellationToken)
        {
            var now = Interlocked.Increment(ref _inFlight);

            int seen;
            while (now > (seen = Volatile.Read(ref _mostInFlight)))
            {
                Interlocked.CompareExchange(ref _mostInFlight, now, seen);
            }

            try
            {
                return await OnSend(url, cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }
    }

    private sealed record ProblemDocument(string? Code, int? Status);
}
