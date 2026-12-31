using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Ticketing.Api.Authentication;
using Ticketing.Application.Catalog.Products;
using Ticketing.Application.Catalog.TicketTypes;
using Ticketing.Application.Catalog.Venues;
using Ticketing.Application.Common;
using Ticketing.Contracts;
using Ticketing.Domain.Catalog;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Api;

/// <summary>
/// Ticket type administration end to end, including how it feeds the publish gate.
/// </summary>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class TicketTypesEndpointTests : IAsyncLifetime
{
    private readonly TicketingApiFactory _factory;

    public TicketTypesEndpointTests(DatabaseFixture fixture)
    {
        _factory = new TicketingApiFactory();
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Create_WithAPrice_Returns201AndEchoesTheMoneyShape()
    {
        using var client = CreateClient(Guid.CreateVersion7());
        var product = await CreateProductAsync(client);

        var response = await client.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/ticket-types",
            new CreateTicketTypeRequest("ADULT", "Adult", new MoneyDto("25.00", "USD"), 1, 10),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);

        var ticketType = await response.Content.ReadTicketingJsonAsync<TicketTypeResponse>(
            TestContext.Current.CancellationToken);

        ticketType.ShouldNotBeNull();
        ticketType.Code.ShouldBe("ADULT");
        ticketType.IsActive.ShouldBeTrue();

        // CLAUDE.md pins money on the wire to a string amount at the currency's precision.
        ticketType.BasePrice.ShouldNotBeNull();
        ticketType.BasePrice!.Amount.ShouldBe("25.00");
        ticketType.BasePrice.Currency.ShouldBe("USD");
    }

    [Fact]
    public async Task Create_WithoutAPrice_Returns201AndLeavesItUnpriced()
    {
        using var client = CreateClient(Guid.CreateVersion7());
        var product = await CreateProductAsync(client);

        var response = await client.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/ticket-types",
            new CreateTicketTypeRequest("CHILD", "Child", null, 1, 10),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);

        var ticketType = await response.Content.ReadTicketingJsonAsync<TicketTypeResponse>(
            TestContext.Current.CancellationToken);

        ticketType!.BasePrice.ShouldBeNull();
    }

    [Fact]
    public async Task Create_WithADuplicateCode_Returns409()
    {
        using var client = CreateClient(Guid.CreateVersion7());
        var product = await CreateProductAsync(client);

        await CreateTicketTypeAsync(client, product.Id, "ADULT");

        // Lowercase, to prove the code is normalised before the uniqueness check rather than
        // letting ADULT and adult coexist.
        var response = await client.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/ticket-types",
            new CreateTicketTypeRequest("adult", "Adult Again", new MoneyDto("30.00", "USD"), 1, 10),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(
            TestContext.Current.CancellationToken);

        problem!.Code.ShouldBe("TICKET_TYPE_CODE_TAKEN");
    }

    [Fact]
    public async Task Create_WithAMalformedAmount_Returns422()
    {
        using var client = CreateClient(Guid.CreateVersion7());
        var product = await CreateProductAsync(client);

        // A comma decimal separator must be refused rather than read as 150 under a server
        // locale that uses commas.
        var response = await client.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/ticket-types",
            new CreateTicketTypeRequest("ADULT", "Adult", new MoneyDto("1,50", "USD"), 1, 10),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(
            TestContext.Current.CancellationToken);

        problem!.Code.ShouldBe("MONEY_AMOUNT_INVALID");
    }

    [Fact]
    public async Task Create_OnAnotherOrganizationsProduct_Returns404()
    {
        var owner = Guid.CreateVersion7();
        using var ownerClient = CreateClient(owner);
        var product = await CreateProductAsync(ownerClient);

        using var strangerClient = CreateClient(Guid.CreateVersion7());

        var response = await strangerClient.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/ticket-types",
            new CreateTicketTypeRequest("ADULT", "Adult", new MoneyDto("25.00", "USD"), 1, 10),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Create_OnAnArchivedProduct_Returns409()
    {
        using var client = CreateClient(Guid.CreateVersion7());
        var product = await CreateProductAsync(client);

        await client.PostAsync(
            $"/api/v1/products/{product.Id}/archive", null, TestContext.Current.CancellationToken);

        var response = await client.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/ticket-types",
            new CreateTicketTypeRequest("ADULT", "Adult", new MoneyDto("25.00", "USD"), 1, 10),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(
            TestContext.Current.CancellationToken);

        problem!.Code.ShouldBe("PRODUCT_ARCHIVED");
    }

    [Fact]
    public async Task Update_WithIfMatch_ChangesThePrice()
    {
        using var client = CreateClient(Guid.CreateVersion7());
        var product = await CreateProductAsync(client);
        var ticketType = await CreateTicketTypeAsync(client, product.Id, "ADULT");

        using var update = new HttpRequestMessage(
            HttpMethod.Put,
            $"/api/v1/products/{product.Id}/ticket-types/{ticketType.Id}")
        {
            Content = JsonContent.Create(
                new UpdateTicketTypeRequest("Adult", new MoneyDto("32.50", "USD"), 2, 8)),
        };
        update.Headers.TryAddWithoutValidation("If-Match", ticketType.ETag);

        var response = await client.SendAsync(update, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var updated = await response.Content.ReadTicketingJsonAsync<TicketTypeResponse>(
            TestContext.Current.CancellationToken);

        updated!.BasePrice!.Amount.ShouldBe("32.50");
        updated.MinPerOrder.ShouldBe(2);
        updated.MaxPerOrder.ShouldBe(8);
        updated.Code.ShouldBe("ADULT");
    }

    [Fact]
    public async Task Update_WithAStaleETag_Returns412()
    {
        using var client = CreateClient(Guid.CreateVersion7());
        var product = await CreateProductAsync(client);
        var ticketType = await CreateTicketTypeAsync(client, product.Id, "ADULT");

        // First write moves the row version.
        using var first = new HttpRequestMessage(
            HttpMethod.Put,
            $"/api/v1/products/{product.Id}/ticket-types/{ticketType.Id}")
        {
            Content = JsonContent.Create(
                new UpdateTicketTypeRequest("Adult", new MoneyDto("26.00", "USD"), 1, 10)),
        };
        first.Headers.TryAddWithoutValidation("If-Match", ticketType.ETag);
        (await client.SendAsync(first, TestContext.Current.CancellationToken))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        // Second write replays the original ETag.
        using var stale = new HttpRequestMessage(
            HttpMethod.Put,
            $"/api/v1/products/{product.Id}/ticket-types/{ticketType.Id}")
        {
            Content = JsonContent.Create(
                new UpdateTicketTypeRequest("Adult", new MoneyDto("27.00", "USD"), 1, 10)),
        };
        stale.Headers.TryAddWithoutValidation("If-Match", ticketType.ETag);

        var response = await client.SendAsync(stale, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
    }

    [Fact]
    public async Task Update_WithoutIfMatch_Returns428()
    {
        using var client = CreateClient(Guid.CreateVersion7());
        var product = await CreateProductAsync(client);
        var ticketType = await CreateTicketTypeAsync(client, product.Id, "ADULT");

        var response = await client.PutAsJsonAsync(
            $"/api/v1/products/{product.Id}/ticket-types/{ticketType.Id}",
            new UpdateTicketTypeRequest("Adult", new MoneyDto("25.00", "USD"), 1, 10),
            TestContext.Current.CancellationToken);

        ((int)response.StatusCode).ShouldBe(428);
    }

    [Fact]
    public async Task List_ReturnsTheProductsTicketTypesOnly()
    {
        using var client = CreateClient(Guid.CreateVersion7());
        var productA = await CreateProductAsync(client);
        var productB = await CreateProductAsync(client, "Second Product");

        await CreateTicketTypeAsync(client, productA.Id, "ADULT");
        await CreateTicketTypeAsync(client, productA.Id, "CHILD");
        await CreateTicketTypeAsync(client, productB.Id, "ADULT");

        var page = await client.GetTicketingJsonAsync<Page<TicketTypeResponse>>(
            $"/api/v1/products/{productA.Id}/ticket-types",
            TestContext.Current.CancellationToken);

        page!.Items.Count.ShouldBe(2);
        page.Items.ShouldAllBe(t => t.ProductId == productA.Id);
    }

    [Fact]
    public async Task List_ForANonexistentProduct_Returns404()
    {
        // An empty page would hide the difference between a typo'd product id and a product
        // that genuinely has no ticket types yet.
        using var client = CreateClient(Guid.CreateVersion7());

        var response = await client.GetAsync(
            $"/api/v1/products/{Guid.CreateVersion7()}/ticket-types",
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Deactivate_IsIdempotentAndReversible()
    {
        using var client = CreateClient(Guid.CreateVersion7());
        var product = await CreateProductAsync(client);
        var ticketType = await CreateTicketTypeAsync(client, product.Id, "ADULT");

        var path = $"/api/v1/products/{product.Id}/ticket-types/{ticketType.Id}";

        var first = await client.PostAsync($"{path}/deactivate", null, TestContext.Current.CancellationToken);
        var second = await client.PostAsync($"{path}/deactivate", null, TestContext.Current.CancellationToken);

        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        second.StatusCode.ShouldBe(HttpStatusCode.OK);

        (await second.Content.ReadTicketingJsonAsync<TicketTypeResponse>(
            TestContext.Current.CancellationToken))!.IsActive.ShouldBeFalse();

        var reactivated = await client.PostAsync(
            $"{path}/activate", null, TestContext.Current.CancellationToken);

        (await reactivated.Content.ReadTicketingJsonAsync<TicketTypeResponse>(
            TestContext.Current.CancellationToken))!.IsActive.ShouldBeTrue();
    }

    [Fact]
    public async Task Publish_WithAPricedTicketTypeButNoSlots_RefusesOnTheSlotRule()
    {
        // The gate now advances past the ticket type rules because the readiness reader counts
        // real rows. Slots are the next M2 slice, so this is the correct remaining refusal.
        using var client = CreateClient(Guid.CreateVersion7());
        var product = await CreateProductAsync(client);
        await CreateTicketTypeAsync(client, product.Id, "ADULT");

        var response = await client.PostAsync(
            $"/api/v1/products/{product.Id}/publish",
            content: null,
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(
            TestContext.Current.CancellationToken);

        problem!.Code.ShouldBe("PRODUCT_NOT_SELLABLE_NO_FUTURE_SLOTS");
    }

    [Fact]
    public async Task Publish_WithAnUnpricedTicketType_RefusesOnThePriceRule()
    {
        using var client = CreateClient(Guid.CreateVersion7());
        var product = await CreateProductAsync(client);

        await client.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/ticket-types",
            new CreateTicketTypeRequest("CHILD", "Child", null, 1, 10),
            TestContext.Current.CancellationToken);

        var response = await client.PostAsync(
            $"/api/v1/products/{product.Id}/publish",
            content: null,
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(
            TestContext.Current.CancellationToken);

        problem!.Code.ShouldBe("PRODUCT_NOT_SELLABLE_TICKET_TYPE_WITHOUT_PRICE");
    }

    [Fact]
    public async Task Publish_WithOnlyDeactivatedTicketTypes_RefusesOnTheTicketTypeRule()
    {
        // A product whose every category is withdrawn has nothing a buyer could choose, so it
        // must read as having no ticket types rather than as ready.
        using var client = CreateClient(Guid.CreateVersion7());
        var product = await CreateProductAsync(client);
        var ticketType = await CreateTicketTypeAsync(client, product.Id, "ADULT");

        await client.PostAsync(
            $"/api/v1/products/{product.Id}/ticket-types/{ticketType.Id}/deactivate",
            null,
            TestContext.Current.CancellationToken);

        var response = await client.PostAsync(
            $"/api/v1/products/{product.Id}/publish",
            content: null,
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(
            TestContext.Current.CancellationToken);

        problem!.Code.ShouldBe("PRODUCT_NOT_SELLABLE_NO_TICKET_TYPES");
    }

    [Fact]
    public async Task Create_WithoutRequiredRole_Returns403()
    {
        var org = Guid.CreateVersion7();
        using var manager = CreateClient(org);
        var product = await CreateProductAsync(manager);

        using var gateStaff = _factory.CreateClient();
        gateStaff.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(organizationId: org, roles: [Roles.GateStaff]));

        var response = await gateStaff.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/ticket-types",
            new CreateTicketTypeRequest("ADULT", "Adult", new MoneyDto("25.00", "USD"), 1, 10),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    private static async Task<ProductResponse> CreateProductAsync(
        HttpClient client,
        string name = "Ticket Type Product")
    {
        var venue = await client.PostAsJsonAsync(
            "/api/v1/venues",
            new CreateVenueRequest($"{name} Venue", "UTC", 1000),
            TestContext.Current.CancellationToken);

        venue.StatusCode.ShouldBe(HttpStatusCode.Created);

        var created = (await venue.Content.ReadTicketingJsonAsync<VenueResponse>(
            TestContext.Current.CancellationToken))!;

        var response = await client.PostAsJsonAsync(
            "/api/v1/products",
            new CreateProductRequest(created.Id, name, ProductKind.Event, null, 100),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);

        return (await response.Content.ReadTicketingJsonAsync<ProductResponse>(
            TestContext.Current.CancellationToken))!;
    }

    private static async Task<TicketTypeResponse> CreateTicketTypeAsync(
        HttpClient client,
        Guid productId,
        string code)
    {
        var response = await client.PostAsJsonAsync(
            $"/api/v1/products/{productId}/ticket-types",
            new CreateTicketTypeRequest(code, code, new MoneyDto("25.00", "USD"), 1, 10),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);

        return (await response.Content.ReadTicketingJsonAsync<TicketTypeResponse>(
            TestContext.Current.CancellationToken))!;
    }

    private HttpClient CreateClient(Guid organizationId)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: organizationId,
                roles: [Roles.ProductManager]));

        return client;
    }

    private sealed record ProblemDocument(string? Code, string? TraceId, int? Status);
}
