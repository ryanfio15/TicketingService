using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Api.Authentication;
using Ticketing.Application.Orders;
using Ticketing.Application.Tickets;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Tickets;
using Ticketing.Infrastructure.Payments;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Orders;

/// <summary>Refunds end to end (docs/design/phase1.md section 11).</summary>
/// <remarks>
/// Driven over HTTP so the policy, the authority check, the three steps and the inventory return
/// are all exercised the way a support agent would reach them.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class RefundFlowTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly Guid _organizationId = Guid.CreateVersion7();

    private Guid _productId;
    private Guid _slotId;
    private Guid _adultId;

    public RefundFlowTests(DatabaseFixture fixture)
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

        _productId = seeded.ProductId;
        _slotId = seeded.SlotId;
        _adultId = seeded.TicketTypeId;
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Refund_OneOfTwoTickets_PartiallyRefundsAndReturnsTheUnit()
    {
        // The case that justifies one ticket per unit: refund half a line and the rest stands.
        using var client = CreateClient(Roles.Finance);
        var (orderId, ticketIds) = await BuyAsync(client, quantity: 2);

        var refund = await RefundAsync(client, orderId, [ticketIds[0]]);

        refund.Status.ShouldBe(RefundStatus.Succeeded);
        refund.Amount.Amount.ShouldBe("25.00");
        refund.Fee.Amount.ShouldBe("0.00");
        refund.TicketIds.ShouldBe([ticketIds[0]]);

        await using var context = _fixture.CreateContext(Tenant());

        var order = await context.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, Token);
        order.Status.ShouldBe(OrderStatus.PartiallyRefunded);
        order.RefundedAmount.ShouldBe(25.00m);

        var refunded = await context.Tickets.AsNoTracking()
            .SingleAsync(t => t.Id == ticketIds[0], Token);
        refunded.Status.ShouldBe(TicketStatus.Refunded);

        var kept = await context.Tickets.AsNoTracking()
            .SingleAsync(t => t.Id == ticketIds[1], Token);
        kept.Status.ShouldBe(TicketStatus.Issued, "the other admission is untouched");

        var pool = await context.InventoryPools.AsNoTracking()
            .SingleAsync(p => p.SlotId == _slotId, Token);

        pool.Sold.ShouldBe(1, "the refunded unit goes back while the slot is still ahead");
    }

    [Fact]
    public async Task Refund_OfATicketAlreadyRefunded_IsRefused()
    {
        // The other ticket's money is still there, so nothing but the ticket itself says no.
        using var client = CreateClient(Roles.Finance);
        var (orderId, ticketIds) = await BuyAsync(client, quantity: 2);
        await RefundAsync(client, orderId, [ticketIds[0]]);

        using var again = await PostRefundAsync(client, orderId, [ticketIds[0]], "a second time");

        again.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await again.Content.ReadFromJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe(TicketErrors.NotRefundable.Code);

        await using var context = _fixture.CreateContext(Tenant());
        (await context.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, Token))
            .RefundedAmount.ShouldBe(25.00m);
        (await context.InventoryPools.AsNoTracking().SingleAsync(p => p.SlotId == _slotId, Token))
            .Sold.ShouldBe(1, "the other ticket is still valid");
    }

    [Fact]
    public async Task Refund_EveryTicket_MarksTheOrderRefunded()
    {
        using var client = CreateClient(Roles.Finance);
        var (orderId, ticketIds) = await BuyAsync(client, quantity: 2);

        var refund = await RefundAsync(client, orderId, ticketIds);

        refund.Amount.Amount.ShouldBe("50.00");

        await using var context = _fixture.CreateContext(Tenant());
        var order = await context.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, Token);

        order.Status.ShouldBe(OrderStatus.Refunded);
    }

    [Fact]
    public async Task Refund_AfterTheCutoff_IsRefused()
    {
        // Spec section 11's per-product policy. A 48-hour cutoff on a slot 30 days out is fine;
        // the test moves the cutoff past the slot instead of moving time, because the clock here
        // is real and the slot is fixed.
        using var client = CreateClient(Roles.Finance);
        var (orderId, ticketIds) = await BuyAsync(client, quantity: 1);

        await SetRefundPolicyAsync(cutoffHours: 24 * 365, fee: 0m);

        using var response = await PostRefundAsync(client, orderId, ticketIds, "too late");

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe(RefundErrors.CutoffPassed.Code);

        await using var context = _fixture.CreateContext(Tenant());
        var ticket = await context.Tickets.AsNoTracking().SingleAsync(t => t.Id == ticketIds[0], Token);

        ticket.Status.ShouldBe(TicketStatus.Issued, "a refused refund changes nothing");
    }

    [Fact]
    public async Task Refund_WithAFee_ReturnsTheNetAndKeepsTheFee()
    {
        using var client = CreateClient(Roles.Finance);
        var (orderId, ticketIds) = await BuyAsync(client, quantity: 1);

        await SetRefundPolicyAsync(cutoffHours: null, fee: 5.00m);

        var refund = await RefundAsync(client, orderId, ticketIds);

        refund.Amount.Amount.ShouldBe("20.00");
        refund.Fee.Amount.ShouldBe("5.00");

        await using var context = _fixture.CreateContext(Tenant());
        var order = await context.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, Token);

        order.RefundedAmount.ShouldBe(20.00m, "the order records what the buyer got back");
    }

    [Fact]
    public async Task Refund_OfARedeemedTicket_IsRefused()
    {
        // Somebody who has been through the gate has had what they paid for.
        using var client = CreateClient(Roles.Finance);
        var (orderId, ticketIds) = await BuyAsync(client, quantity: 1);

        await RedeemAsync(ticketIds[0]);

        using var response = await PostRefundAsync(client, orderId, ticketIds, "used already");

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe(TicketErrors.AlreadyRedeemed.Code);
    }

    [Fact]
    public async Task Refund_AboveASupportAgentsLimit_IsForbidden()
    {
        // Spec section 11: "Support can override within their amount limit; Finance has no
        // limit." 24 tickets at 25.00 is 600.00, past the 500.00 Support ceiling.
        using var support = CreateClient(Roles.Support);
        var (orderId, ticketIds) = await BuyAsync(support, quantity: 24);

        using var response = await PostRefundAsync(support, orderId, ticketIds, "goodwill");

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe(RefundErrors.ExceedsAuthority.Code);

        // And Finance may do what Support may not.
        using var finance = CreateClient(Roles.Finance);
        var refund = await RefundAsync(finance, orderId, ticketIds);

        refund.Amount.Amount.ShouldBe("600.00");
    }

    [Fact]
    public async Task Refund_NamingAnotherOrdersTicket_IsRefused()
    {
        using var client = CreateClient(Roles.Finance);
        var (firstOrder, _) = await BuyAsync(client, quantity: 1);
        var (_, otherTickets) = await BuyAsync(client, quantity: 1);

        using var response = await PostRefundAsync(client, firstOrder, otherTickets, "wrong order");

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe(RefundErrors.TicketsNotOnOrder.Code);
    }

    [Fact]
    public async Task Refund_WhenTheProviderRefuses_LeavesTicketsInvalidAndQueuesTheRefund()
    {
        // Spec section 11: "the tickets stay invalid because money is owed, not tickets."
        using var client = CreateClient(Roles.Finance);
        var (orderId, ticketIds) = await BuyAsync(client, quantity: 1);

        FakePaymentGateway.RefuseRefunds = true;

        try
        {
            var refund = await RefundAsync(client, orderId, ticketIds);

            refund.Status.ShouldBe(RefundStatus.Failed);
            refund.FailureReason.ShouldNotBeNullOrWhiteSpace();
        }
        finally
        {
            FakePaymentGateway.RefuseRefunds = false;
        }

        await using var context = _fixture.CreateContext(Tenant());

        var ticket = await context.Tickets.AsNoTracking()
            .SingleAsync(t => t.Id == ticketIds[0], Token);

        ticket.Status.ShouldBe(
            TicketStatus.Refunded,
            "the admission stays invalid; it is the money that is outstanding");

        var failed = await context.Refunds.AsNoTracking()
            .CountAsync(r => r.OrderId == orderId && r.Status == RefundStatus.Failed, Token);

        failed.ShouldBe(1, "the finance queue is what a failed refund lands in");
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

    private async Task SetRefundPolicyAsync(int? cutoffHours, decimal fee)
    {
        await using var context = _fixture.CreateContext(Tenant());

        var product = await context.Products.SingleAsync(p => p.Id == _productId, Token);
        product.SetRefundPolicy(cutoffHours, fee).IsSuccess.ShouldBeTrue();

        await context.SaveChangesAsync(Token);
    }

    private async Task RedeemAsync(Guid ticketId)
    {
        await using var context = _fixture.CreateContext(Tenant());

        var ticket = await context.Tickets.SingleAsync(t => t.Id == ticketId, Token);
        var venueId = await context.Slots
            .Where(s => s.Id == ticket.SlotId)
            .Join(context.Products, s => s.ProductId, p => p.Id, (_, p) => p.VenueId)
            .SingleAsync(Token);

        await using var scope = _factory.Services.CreateAsyncScope();
        var repository = scope.ServiceProvider
            .GetRequiredService<ITicketRedemptionRepository>();

        // Scanned inside the ticket's own entry window. The seeded slot is 30 days out, so a
        // scan at the wall clock would be NotYetValid -- correct behaviour, and nothing to do
        // with what this test is about.
        var admitted = await repository.TryRedeemAsync(
            ticket.Code, ticket.Version, venueId, ticket.ValidFrom.AddMinutes(1), Token);

        admitted.ShouldNotBeNull("the test needs a genuinely redeemed ticket");
    }

    private async Task<(Guid OrderId, IReadOnlyList<Guid> TicketIds)> BuyAsync(
        HttpClient client,
        int quantity)
    {
        var cart = await CheckoutHelper.CreateCartAsync(client, Token);
        await CheckoutHelper.AddItemAsync(client, cart, _slotId, _adultId, quantity, Token);
        var orderId = await CheckoutHelper.CheckoutAsync(client, cart, Token);

        string providerRef;

        await using (var context = _fixture.CreateContext(Tenant()))
        {
            providerRef = (await context.Payments.AsNoTracking()
                .SingleAsync(p => p.OrderId == orderId, Token)).ProviderRef;
        }

        FakePaymentGateway.Settle(providerRef);

        var body = FakePaymentGateway.WebhookBodyFor(
            providerRef, "evt_" + Guid.CreateVersion7().ToString("N"));

        using (var anonymous = _factory.CreateClient())
        using (var request = new HttpRequestMessage(
            HttpMethod.Post, "/api/v1/webhooks/payments/fake")
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        })
        {
            request.Headers.Add(FakePaymentGateway.SignatureHeader, FakePaymentGateway.Sign(body));

            using var response = await anonymous.SendAsync(request, Token);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        var tickets = await client.GetTicketingJsonAsync<IReadOnlyList<TicketResponse>>(
            $"/api/v1/orders/{orderId}/tickets", Token);

        return (orderId, [.. tickets!.Select(t => t.Id)]);
    }

    private static async Task<RefundResponse> RefundAsync(
        HttpClient client,
        Guid orderId,
        IReadOnlyList<Guid> ticketIds)
    {
        using var response = await PostRefundAsync(client, orderId, ticketIds, "test refund");

        response.StatusCode.ShouldBe(HttpStatusCode.Created);

        return (await response.Content.ReadTicketingJsonAsync<RefundResponse>(Token))!;
    }

    private static Task<HttpResponseMessage> PostRefundAsync(
        HttpClient client,
        Guid orderId,
        IReadOnlyList<Guid> ticketIds,
        string reason)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/v1/orders/{orderId}/refunds")
        {
            Content = JsonContent.Create(new RefundRequest(ticketIds, reason)),
        };

        request.Headers.Add("Idempotency-Key", Guid.CreateVersion7().ToString());

        return client.SendAsync(request, Token);
    }

    private sealed record ProblemDocument(string? Code, int? Status);
}
