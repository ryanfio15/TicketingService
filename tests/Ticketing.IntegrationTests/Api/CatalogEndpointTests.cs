using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Ticketing.Api.Authentication;
using Ticketing.Contracts;
using Ticketing.Domain.Catalog;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Api;

/// <summary>
/// The shopper-facing catalog (ADR 0029).
/// </summary>
/// <remarks>
/// The rule under test is "nothing unpublished, ever". These cases use a token with
/// <em>no</em> catalog roles at all, which is what a storefront's own caller looks like: if any of
/// them passed only because the token happened to carry <c>ProductManager</c>, the endpoint would
/// be useless for the thing it was added for.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class CatalogEndpointTests : IAsyncLifetime
{
    private static readonly DateOnly RunStart = new(2027, 6, 1);

    private readonly TicketingApiFactory _factory;

    public CatalogEndpointTests(DatabaseFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);

        _factory = new TicketingApiFactory();
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task ListProducts_WithoutAnyCatalogRole_ListsWhatIsPublished()
    {
        var org = Guid.CreateVersion7();
        using var manager = CreateClient(org, Roles.ProductManager);
        var published = await PublishableProductAsync(manager, "On Sale");

        // A shopper's token: authenticated, and holding nothing that the administrative catalog
        // endpoints would accept.
        using var shopper = CreateClient(org);

        var page = await shopper.GetTicketingJsonAsync<Page<CatalogProductResponse>>(
            "/api/v1/catalog/products", TestContext.Current.CancellationToken);

        page.ShouldNotBeNull();
        page.Items.ShouldContain(p => p.Id == published.Id);
    }

    [Fact]
    public async Task ListProducts_WithADraft_DoesNotListIt()
    {
        // The whole point of the endpoint. A draft is an organization's unfinished work and must
        // not be visible to anybody buying.
        var org = Guid.CreateVersion7();
        using var manager = CreateClient(org, Roles.ProductManager);
        var draft = await CreateProductAsync(manager, "Still A Draft");

        using var shopper = CreateClient(org);

        var page = await shopper.GetTicketingJsonAsync<Page<CatalogProductResponse>>(
            "/api/v1/catalog/products", TestContext.Current.CancellationToken);

        page!.Items.ShouldNotContain(p => p.Id == draft.Id);
    }

    [Fact]
    public async Task GetProduct_ThatIsADraft_Returns404AndNot403()
    {
        // 404 rather than 403, deliberately: "this exists but you may not see it" tells a stranger
        // that something is being prepared, which is not theirs to know (CLAUDE.md status codes).
        var org = Guid.CreateVersion7();
        using var manager = CreateClient(org, Roles.ProductManager);
        var draft = await CreateProductAsync(manager, "Hidden");

        using var shopper = CreateClient(org);

        var response = await shopper.GetAsync(
            new Uri($"/api/v1/catalog/products/{draft.Id}", UriKind.Relative),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetProduct_FromAnotherOrganization_Returns404()
    {
        var owner = Guid.CreateVersion7();
        using var manager = CreateClient(owner, Roles.ProductManager);
        var published = await PublishableProductAsync(manager, "Theirs");

        // Published, and real, but not this caller's. The tenant comes from the token, never from
        // the route (invariant 7).
        using var stranger = CreateClient(Guid.CreateVersion7());

        var response = await stranger.GetAsync(
            new Uri($"/api/v1/catalog/products/{published.Id}", UriKind.Relative),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetProduct_Published_CarriesTheVenueTimeZone()
    {
        // Without it a storefront cannot say what "19:30" means, and a buyer can arrive on the
        // wrong evening. The times themselves stay UTC on the wire.
        var org = Guid.CreateVersion7();
        using var manager = CreateClient(org, Roles.ProductManager);
        var published = await PublishableProductAsync(manager, "Timed");

        using var shopper = CreateClient(org);

        var product = await shopper.GetTicketingJsonAsync<CatalogProductResponse>(
            $"/api/v1/catalog/products/{published.Id}", TestContext.Current.CancellationToken);

        product.ShouldNotBeNull();
        product.VenueTimeZoneId.ShouldBe("America/New_York");
        product.VenueName.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task ListSlots_WhoseSalesWindowIsAlreadyOpen_SaysSo()
    {
        // Sales close at the start, and the start is in 2027, so these are on sale today: a
        // ticket for a show next June is exactly the normal case.
        var org = Guid.CreateVersion7();
        using var manager = CreateClient(org, Roles.ProductManager);
        var published = await PublishableProductAsync(manager, "With Slots");

        using var shopper = CreateClient(org);

        var page = await shopper.GetTicketingJsonAsync<Page<CatalogSlotResponse>>(
            $"/api/v1/catalog/products/{published.Id}/slots",
            TestContext.Current.CancellationToken);

        page.ShouldNotBeNull();
        page.Items.ShouldNotBeEmpty();
        page.Items.ShouldAllBe(slot => slot.IsOnSaleNow);
        page.Items.ShouldAllBe(slot => slot.SalesOpenAt == null);
    }

    [Fact]
    public async Task ListSlots_WhoseSalesHaveNotOpenedYet_SaysSo()
    {
        // The on-sale case this system exists for: the window opens an hour before the start, so
        // today the slot is listed and is not yet buyable. The server decides that, not the
        // visitor's clock, which is the whole reason the field is on the response.
        var org = Guid.CreateVersion7();
        using var manager = CreateClient(org, Roles.ProductManager);
        var product = await CreateProductAsync(manager, "Not Open Yet");

        var slots = await manager.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/slots",
            new CreateSlotsRequest(
                RunStart,
                RunStart,
                new TimeOnly(19, 30),
                new TimeOnly(19, 30),
                IntervalMinutes: 60,
                DurationMinutes: 60,
                DaysOfWeek: null,
                SalesOpenMinutesBeforeStart: 60,
                SalesCloseMinutesBeforeStart: 0),
            TestContext.Current.CancellationToken);

        slots.StatusCode.ShouldBe(HttpStatusCode.Created);

        var ticketType = await manager.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/ticket-types",
            new CreateTicketTypeRequest("ADULT", "Adult", new MoneyDto("25.00", "USD"), 1, 10),
            TestContext.Current.CancellationToken);

        ticketType.StatusCode.ShouldBe(HttpStatusCode.Created);

        var published = await manager.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/publish",
            new PublishProductRequest(),
            TestContext.Current.CancellationToken);

        published.StatusCode.ShouldBe(HttpStatusCode.OK);

        using var shopper = CreateClient(org);

        var page = await shopper.GetTicketingJsonAsync<Page<CatalogSlotResponse>>(
            $"/api/v1/catalog/products/{product.Id}/slots",
            TestContext.Current.CancellationToken);

        page!.Items.ShouldNotBeEmpty();
        page.Items.ShouldAllBe(slot => !slot.IsOnSaleNow);
        page.Items.ShouldAllBe(slot => slot.SalesOpenAt != null);
    }

    [Fact]
    public async Task ListTicketTypes_WithOneTakenOffSale_LeavesItOut()
    {
        var org = Guid.CreateVersion7();
        using var manager = CreateClient(org, Roles.ProductManager);
        var published = await PublishableProductAsync(manager, "Mixed Tickets");

        var extra = await manager.PostAsJsonAsync(
            $"/api/v1/products/{published.Id}/ticket-types",
            new CreateTicketTypeRequest("CHILD", "Child", new MoneyDto("10.00", "USD"), 1, 10),
            TestContext.Current.CancellationToken);

        extra.StatusCode.ShouldBe(HttpStatusCode.Created);

        var created = await extra.Content.ReadTicketingJsonAsync<TicketTypeResponse>(
            TestContext.Current.CancellationToken);

        var deactivated = await manager.PostAsync(
            new Uri(
                $"/api/v1/products/{published.Id}/ticket-types/{created!.Id}/deactivate",
                UriKind.Relative),
            content: null,
            TestContext.Current.CancellationToken);

        deactivated.StatusCode.ShouldBe(HttpStatusCode.OK);

        using var shopper = CreateClient(org);

        var page = await shopper.GetTicketingJsonAsync<Page<CatalogTicketTypeResponse>>(
            $"/api/v1/catalog/products/{published.Id}/ticket-types",
            TestContext.Current.CancellationToken);

        page!.Items.ShouldNotContain(t => t.Id == created.Id);
        page.Items.ShouldContain(t => t.Code == "ADULT");
    }

    [Fact]
    public async Task ListProducts_WithoutAToken_Returns401()
    {
        // There is no anonymous catalog: the organization comes from the token, so a request
        // without one has no tenant to list (ADR 0029, CatalogController's remarks).
        using var client = _factory.CreateClient();

        var response = await client.GetAsync(
            new Uri("/api/v1/catalog/products", UriKind.Relative),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    private static async Task<ProductResponse> PublishableProductAsync(
        HttpClient client, string name)
    {
        var product = await CreateProductAsync(client, name);

        var slots = await client.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/slots",
            new CreateSlotsRequest(
                RunStart,
                RunStart.AddDays(1),
                new TimeOnly(19, 30),
                new TimeOnly(20, 30),
                IntervalMinutes: 60,
                DurationMinutes: 60,
                DaysOfWeek: null,
                SalesOpenMinutesBeforeStart: null,
                SalesCloseMinutesBeforeStart: 0),
            TestContext.Current.CancellationToken);

        slots.StatusCode.ShouldBe(HttpStatusCode.Created);

        var ticketType = await client.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/ticket-types",
            new CreateTicketTypeRequest("ADULT", "Adult", new MoneyDto("25.00", "USD"), 1, 10),
            TestContext.Current.CancellationToken);

        ticketType.StatusCode.ShouldBe(HttpStatusCode.Created);

        var published = await client.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/publish",
            new PublishProductRequest(),
            TestContext.Current.CancellationToken);

        published.StatusCode.ShouldBe(HttpStatusCode.OK);

        var response = await published.Content.ReadTicketingJsonAsync<ProductResponse>(
            TestContext.Current.CancellationToken);

        response!.Status.ShouldBe(ProductStatus.Published);

        return response;
    }

    private static async Task<ProductResponse> CreateProductAsync(HttpClient client, string name)
    {
        var venue = await client.PostAsJsonAsync(
            "/api/v1/venues",
            new CreateVenueRequest($"{name} Venue", "America/New_York", 500),
            TestContext.Current.CancellationToken);

        venue.StatusCode.ShouldBe(HttpStatusCode.Created);

        var created = await venue.Content.ReadTicketingJsonAsync<VenueResponse>(
            TestContext.Current.CancellationToken);

        var product = await client.PostAsJsonAsync(
            "/api/v1/products",
            new CreateProductRequest(created!.Id, name, ProductKind.Event, null, 100),
            TestContext.Current.CancellationToken);

        product.StatusCode.ShouldBe(HttpStatusCode.Created);

        return (await product.Content.ReadTicketingJsonAsync<ProductResponse>(
            TestContext.Current.CancellationToken))!;
    }

    private HttpClient CreateClient(Guid organizationId, params string[] roles)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(organizationId: organizationId, roles: roles));

        return client;
    }
}
