using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Api.Authentication;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Application.Orders;
using Ticketing.Application.Tickets;
using Ticketing.Contracts;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Tickets;
using Ticketing.Infrastructure.Payments;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Catalog;

/// <summary>
/// Cancelling a slot, and the clean-up that follows (docs/design/phase1.md section 11).
/// </summary>
/// <remarks>
/// The request half is driven over HTTP, the way an operator reaches it. The clean-up half is
/// driven by resolving <see cref="SlotCancellationProcessor"/> and calling it a batch at a time:
/// that is exactly what the worker's loop does, and it lets the batching itself be asserted
/// rather than waited on.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class SlotCancellationFlowTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly Guid _organizationId = Guid.CreateVersion7();

    private Guid _venueId;
    private Guid _slotId;
    private Guid _adultId;

    public SlotCancellationFlowTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
        _factory = new TicketingApiFactory();
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
    }

    public async ValueTask InitializeAsync()
    {
        FakePaymentGateway.Reset();

        var seeded = await CheckoutHelper.SeedSellableProductAsync(
            _fixture, Tenant(), _organizationId, Token);

        _venueId = seeded.VenueId;
        _slotId = seeded.SlotId;
        _adultId = seeded.TicketTypeId;
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Cancel_StopsTheSlotSellingAndQueuesTheCleanUp()
    {
        using var client = CreateClient(Roles.ProductManager);
        await BuyAsync(quantity: 2);

        var progress = await CancelAsync(client, "Storm damage");

        progress.Status.ShouldBe(SlotCancellationStatus.Pending);
        progress.TicketCount.ShouldBe(2, "both admissions are waiting to be voided");
        progress.VoidedCount.ShouldBe(0, "the worker has not run yet");
        progress.Reason.ShouldBe("Storm damage");

        await using var context = _fixture.CreateContext(Tenant());

        var slot = await context.Slots.AsNoTracking().SingleAsync(s => s.Id == _slotId, Token);
        slot.Status.ShouldBe(
            SlotStatus.Cancelled,
            "the slot stops selling in the request, not when the last refund settles");

        var announced = await context.OutboxMessages.AsNoTracking()
            .CountAsync(m => m.Type == "slot.cancelled", Token);

        announced.ShouldBe(1, "spec section 9.11 fans the cancellation out to every channel");
    }

    [Fact]
    public async Task Cancel_WhenAlreadyCancelled_ReturnsTheSameCleanUp()
    {
        // The obvious reaction to a request that seems slow is to send it again, and a second
        // clean-up would double-refund everybody on the slot.
        using var client = CreateClient(Roles.ProductManager);
        await BuyAsync(quantity: 1);

        var first = await CancelAsync(client, "Storm damage");
        var second = await CancelAsync(client, "Storm damage, again");

        second.Reason.ShouldBe(first.Reason, "the first cancellation stands");

        await using var context = _fixture.CreateContext(Tenant());

        var rows = await context.SlotCancellations.AsNoTracking()
            .CountAsync(c => c.SlotId == _slotId, Token);

        rows.ShouldBe(1);
    }

    [Fact]
    public async Task Cancel_WithoutAReason_IsRefused()
    {
        using var client = CreateClient(Roles.ProductManager);

        using var response = await PostCancelAsync(client, reason: "   ");

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe(SlotErrors.CancellationReasonRequired.Code);

        await using var context = _fixture.CreateContext(Tenant());
        var slot = await context.Slots.AsNoTracking().SingleAsync(s => s.Id == _slotId, Token);

        slot.Status.ShouldBe(SlotStatus.Scheduled, "a refused cancellation changes nothing");
    }

    [Fact]
    public async Task GetCancellation_ForASlotNeverCancelled_Is404()
    {
        using var client = CreateClient(Roles.ProductManager);

        using var response = await client.GetAsync(
            new Uri($"/api/v1/slots/{_slotId}/cancellation", UriKind.Relative), Token);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task CleanUp_VoidsEveryTicketRefundsEveryOrderAndReturnsTheUnits()
    {
        using var client = CreateClient(Roles.ProductManager);

        var first = await BuyAsync(quantity: 2);
        var second = await BuyAsync(quantity: 1);

        await CancelAsync(client, "Storm damage");

        var batch = await ProcessAsync(batchSize: 100);

        batch.Voided.ShouldBe(3);
        batch.RefundedOrders.ShouldBe(2, "one refund per order, not per ticket");
        batch.FailedRefunds.ShouldBe(0);
        batch.Finished.ShouldBeTrue();

        await using var context = _fixture.CreateContext(Tenant());

        var tickets = await context.Tickets.AsNoTracking()
            .Where(t => t.SlotId == _slotId)
            .ToListAsync(Token);

        tickets.Count.ShouldBe(3);
        tickets.ShouldAllBe(t => t.Status == TicketStatus.Voided);

        var orders = await context.Orders.AsNoTracking()
            .Where(o => o.Id == first.OrderId || o.Id == second.OrderId)
            .ToListAsync(Token);

        orders.ShouldAllBe(o => o.Status == OrderStatus.Refunded);

        var refunds = await context.Refunds.AsNoTracking()
            .Where(r => r.OrderId == first.OrderId || r.OrderId == second.OrderId)
            .ToListAsync(Token);

        refunds.Count.ShouldBe(2);
        refunds.ShouldAllBe(r => r.Status == RefundStatus.Succeeded);
        refunds.ShouldAllBe(r => r.Fee == 0m, "the venue called it off, so it keeps nothing");
        refunds.Single(r => r.OrderId == first.OrderId).Amount.ShouldBe(50.00m);
        refunds.Single(r => r.OrderId == second.OrderId).Amount.ShouldBe(25.00m);

        var pool = await context.InventoryPools.AsNoTracking()
            .SingleAsync(p => p.SlotId == _slotId, Token);

        pool.Sold.ShouldBe(0, "every unit goes back while the slot is still ahead");

        var progress = await ReadProgressAsync(client);

        progress.Status.ShouldBe(SlotCancellationStatus.Completed);
        progress.VoidedCount.ShouldBe(3);
        progress.RefundedOrderCount.ShouldBe(2);
        progress.CompletedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task CleanUp_WorksInBatchesAndReportsProgressBetweenThem()
    {
        // Spec section 11: "in batches of 100". The size is what makes a four-thousand-admission
        // cancellation forty recoverable steps, so the batching is the behaviour under test; two
        // is used here for the same reason a hundred is used in production.
        using var client = CreateClient(Roles.ProductManager);
        await BuyAsync(quantity: 3);

        await CancelAsync(client, "Storm damage");

        var firstPass = await ProcessAsync(batchSize: 2);

        firstPass.Voided.ShouldBe(2);
        firstPass.Finished.ShouldBeFalse();

        var midway = await ReadProgressAsync(client);

        midway.Status.ShouldBe(
            SlotCancellationStatus.InProgress,
            "an operator watching a long clean-up can see it moving");

        midway.VoidedCount.ShouldBe(2);
        midway.TicketCount.ShouldBe(3, "and what it is working towards");

        var secondPass = await ProcessAsync(batchSize: 2);

        secondPass.Voided.ShouldBe(1);
        secondPass.Finished.ShouldBeTrue();

        var finished = await ReadProgressAsync(client);
        finished.VoidedCount.ShouldBe(3);

        var idle = await ProcessAsync(batchSize: 2);
        idle.DidWork.ShouldBeFalse("a finished cancellation is not picked up again");
    }

    [Fact]
    public async Task CleanUp_WhenTheProviderRefuses_LeavesTicketsVoidAndQueuesTheRefund()
    {
        // Spec section 11: "A failed refund goes to a finance queue; the tickets stay invalid
        // because money is owed, not tickets."
        using var client = CreateClient(Roles.ProductManager);
        var purchase = await BuyAsync(quantity: 1);

        await CancelAsync(client, "Storm damage");

        FakePaymentGateway.RefuseRefunds = true;

        SlotCancellationBatch batch;

        try
        {
            batch = await ProcessAsync(batchSize: 100);
        }
        finally
        {
            FakePaymentGateway.RefuseRefunds = false;
        }

        batch.Voided.ShouldBe(1);
        batch.FailedRefunds.ShouldBe(1);
        batch.RefundedOrders.ShouldBe(0);

        await using var context = _fixture.CreateContext(Tenant());

        var ticket = await context.Tickets.AsNoTracking()
            .SingleAsync(t => t.SlotId == _slotId, Token);

        ticket.Status.ShouldBe(TicketStatus.Voided, "the admission is dead whatever the bank says");

        var refund = await context.Refunds.AsNoTracking()
            .SingleAsync(r => r.OrderId == purchase.OrderId, Token);

        refund.Status.ShouldBe(RefundStatus.Failed);
        refund.FailureReason.ShouldNotBeNullOrWhiteSpace();

        var progress = await ReadProgressAsync(client);
        progress.FailedRefundCount.ShouldBe(1, "the operator sees what finance has to chase");
    }

    [Fact]
    public async Task CleanUp_LeavesAnAdmissionThatAlreadyWentThroughTheGate()
    {
        // A slot cancelled after the doors opened. Somebody has already been admitted, and
        // rewriting their redemption to a void would make the gate report lie about the evening.
        using var client = CreateClient(Roles.ProductManager);
        var purchase = await BuyAsync(quantity: 2);

        await RedeemAsync(purchase.TicketIds[0]);
        await CancelAsync(client, "Evacuated mid-show");

        var batch = await ProcessAsync(batchSize: 100);

        batch.Voided.ShouldBe(1, "only the admission nobody used");

        await using var context = _fixture.CreateContext(Tenant());

        var used = await context.Tickets.AsNoTracking()
            .SingleAsync(t => t.Id == purchase.TicketIds[0], Token);

        used.Status.ShouldBe(TicketStatus.Redeemed, "the gate report still says they came in");
        used.RedemptionCount.ShouldBe(1);

        var unused = await context.Tickets.AsNoTracking()
            .SingleAsync(t => t.Id == purchase.TicketIds[1], Token);

        unused.Status.ShouldBe(TicketStatus.Voided);

        var refund = await context.Refunds.AsNoTracking()
            .SingleAsync(r => r.OrderId == purchase.OrderId, Token);

        refund.Amount.ShouldBe(25.00m, "only the unused admission's frozen price comes back");
    }

    [Fact]
    public async Task CleanUp_WhenAnOrderIsPaidAfterwards_RefundsThatOneToo()
    {
        // Checked out before the cancellation, paid after everything had been cleaned up.
        using var client = CreateClient(Roles.ProductManager);
        using var buyer = CreateClient(Roles.Support);
        var orderId = await CheckOutAsync(buyer, quantity: 1);

        await CancelAsync(client, "Storm damage");
        (await ProcessAsync(batchSize: 100)).Finished.ShouldBeTrue();

        await PayAsync(orderId);
        await ProcessAsync(batchSize: 100);

        await using var context = _fixture.CreateContext(Tenant());
        (await context.Tickets.AsNoTracking().SingleAsync(t => t.OrderId == orderId, Token))
            .Status.ShouldBe(TicketStatus.Voided);
        (await context.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, Token))
            .Status.ShouldBe(OrderStatus.Refunded);
        (await context.InventoryPools.AsNoTracking().SingleAsync(p => p.SlotId == _slotId, Token))
            .Sold.ShouldBe(0);
        (await ReadProgressAsync(client)).Status.ShouldBe(SlotCancellationStatus.Completed);
    }

    [Fact]
    public async Task CleanUp_SkipsAnOrderASupportAgentAlreadyRefunded()
    {
        // The race worth covering: a support agent refunds in full while the cancellation is
        // queued. The clean-up must not try to return the money a second time.
        using var client = CreateClient(Roles.ProductManager);
        var purchase = await BuyAsync(quantity: 1);

        using var finance = CreateClient(Roles.Finance);
        await RefundAsync(finance, purchase.OrderId, purchase.TicketIds);

        await CancelAsync(client, "Storm damage");

        var batch = await ProcessAsync(batchSize: 100);

        batch.Voided.ShouldBe(0, "the refunded admission is no longer issued");
        batch.RefundedOrders.ShouldBe(0);

        await using var context = _fixture.CreateContext(Tenant());

        var order = await context.Orders.AsNoTracking()
            .SingleAsync(o => o.Id == purchase.OrderId, Token);

        order.RefundedAmount.ShouldBe(25.00m, "refunded once, not twice");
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

    /// <summary>Runs one batch exactly as the worker's loop does.</summary>
    private async Task<SlotCancellationBatch> ProcessAsync(int batchSize)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<SlotCancellationProcessor>();

        // Targeted at this test's own slot. The fixture database is shared across the collection,
        // so the worker's "oldest unfinished anywhere" entry point would happily pick up another
        // test's cancellation and make this one assert on somebody else's counts.
        return await processor.ProcessSlotAsync(_slotId, batchSize, Token);
    }

    private async Task<SlotCancellationResponse> CancelAsync(HttpClient client, string reason)
    {
        using var response = await PostCancelAsync(client, reason);

        response.StatusCode.ShouldBe(
            HttpStatusCode.Accepted,
            "the slot is cancelled now; the voids and refunds follow");

        return (await response.Content.ReadTicketingJsonAsync<SlotCancellationResponse>(Token))!;
    }

    private Task<HttpResponseMessage> PostCancelAsync(HttpClient client, string reason)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/slots/{_slotId}/cancel")
        {
            Content = JsonContent.Create(new CancelSlotRequest(reason)),
        };

        return client.SendAsync(request, Token);
    }

    private async Task<SlotCancellationResponse> ReadProgressAsync(HttpClient client) =>
        (await client.GetTicketingJsonAsync<SlotCancellationResponse>(
            $"/api/v1/slots/{_slotId}/cancellation", Token))!;

    private async Task RedeemAsync(Guid ticketId)
    {
        await using var context = _fixture.CreateContext(Tenant());
        var ticket = await context.Tickets.SingleAsync(t => t.Id == ticketId, Token);

        await using var scope = _factory.Services.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<ITicketRedemptionRepository>();

        // Inside the ticket's own entry window: the seeded slot is 30 days out, so a scan at the
        // wall clock would be NotYetValid, which is correct and nothing to do with this test.
        var admitted = await repository.TryRedeemAsync(
            ticket.Code, ticket.Version, _venueId, ticket.ValidFrom.AddMinutes(1), Token);

        admitted.ShouldNotBeNull("the test needs a genuinely redeemed ticket");
    }

    private static async Task RefundAsync(
        HttpClient client,
        Guid orderId,
        IReadOnlyList<Guid> ticketIds)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/orders/{orderId}/refunds")
        {
            Content = JsonContent.Create(new RefundRequest(ticketIds, "changed their mind")),
        };

        request.Headers.Add("Idempotency-Key", Guid.CreateVersion7().ToString());

        using var response = await client.SendAsync(request, Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    private async Task<Purchase> BuyAsync(int quantity)
    {
        using var buyer = CreateClient(Roles.Support);
        var orderId = await CheckOutAsync(buyer, quantity);
        await PayAsync(orderId);

        var tickets = await buyer.GetTicketingJsonAsync<IReadOnlyList<TicketResponse>>(
            $"/api/v1/orders/{orderId}/tickets", Token);

        return new Purchase(orderId, [.. tickets!.Select(t => t.Id)]);
    }

    private async Task<Guid> CheckOutAsync(HttpClient buyer, int quantity)
    {
        var cart = await CheckoutHelper.CreateCartAsync(buyer, Token);
        await CheckoutHelper.AddItemAsync(buyer, cart, _slotId, _adultId, quantity, Token);

        return await CheckoutHelper.CheckoutAsync(buyer, cart, Token);
    }

    private async Task PayAsync(Guid orderId)
    {
        string providerRef;

        await using (var context = _fixture.CreateContext(Tenant()))
        {
            providerRef = (await context.Payments.AsNoTracking()
                .SingleAsync(p => p.OrderId == orderId, Token)).ProviderRef;
        }

        FakePaymentGateway.Settle(providerRef);

        var body = FakePaymentGateway.WebhookBodyFor(
            providerRef, "evt_" + Guid.CreateVersion7().ToString("N"));

        using var anonymous = _factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Post, "/api/v1/webhooks/payments/fake")
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(FakePaymentGateway.SignatureHeader, FakePaymentGateway.Sign(body));

        using var response = await anonymous.SendAsync(request, Token);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private sealed record Purchase(Guid OrderId, IReadOnlyList<Guid> TicketIds);

    private sealed record ProblemDocument(string? Code, int? Status);
}
