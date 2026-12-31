using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Ticketing.Api.Authentication;
using Ticketing.Application.Catalog.Products;
using Ticketing.Application.Catalog.Venues;
using Ticketing.Application.Common;
using Ticketing.Contracts;
using Ticketing.Domain.Catalog;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Api;

/// <summary>
/// Product administration end to end, including the publish gate.
/// </summary>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class ProductsEndpointTests : IAsyncLifetime
{
    private readonly TicketingApiFactory _factory;

    public ProductsEndpointTests(DatabaseFixture fixture)
    {
        _factory = new TicketingApiFactory();
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Create_WithExistingVenue_Returns201InDraft()
    {
        var org = Guid.CreateVersion7();
        using var client = CreateClient(org);
        var venue = await CreateVenueAsync(client, "Product Venue");

        var response = await client.PostAsJsonAsync(
            "/api/v1/products",
            new CreateProductRequest(venue.Id, "Evening Show", ProductKind.Event, "Nightly", 120),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);

        var product = await response.Content.ReadTicketingJsonAsync<ProductResponse>(
            TestContext.Current.CancellationToken);

        product.ShouldNotBeNull();
        product.Status.ShouldBe(ProductStatus.Draft);
        product.VenueId.ShouldBe(venue.Id);
        product.Kind.ShouldBe(ProductKind.Event);
        product.DefaultSlotCapacity.ShouldBe(120);
    }

    [Fact]
    public async Task Create_WithVenueFromAnotherOrganization_Returns404()
    {
        // The venue id is real, but not visible to this caller. Reporting 404 rather than 422
        // keeps another tenant's ids unprobeable.
        var owner = Guid.CreateVersion7();
        using var ownerClient = CreateClient(owner);
        var venue = await CreateVenueAsync(ownerClient, "Someone Elses Venue");

        var stranger = Guid.CreateVersion7();
        using var strangerClient = CreateClient(stranger);

        var response = await strangerClient.PostAsJsonAsync(
            "/api/v1/products",
            new CreateProductRequest(venue.Id, "Borrowed Venue", ProductKind.Event, null, 10),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(
            TestContext.Current.CancellationToken);

        problem!.Code.ShouldBe("PRODUCT_VENUE_NOT_FOUND");
    }

    [Fact]
    public async Task Publish_WithNoTicketTypes_Returns409NamingTheUnmetRule()
    {
        // The M2 publish gate (spec 12.6), first rule. A product with no ticket types at all
        // fails here; TicketTypesEndpointTests covers the rules past this one.
        var org = Guid.CreateVersion7();
        using var client = CreateClient(org);
        var venue = await CreateVenueAsync(client, "Unsellable Venue");
        var product = await CreateProductAsync(client, venue.Id, "Not Ready");

        var response = await client.PostAsync(
            $"/api/v1/products/{product.Id}/publish",
            content: null,
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(
            TestContext.Current.CancellationToken);

        problem!.Code.ShouldBe("PRODUCT_NOT_SELLABLE_NO_TICKET_TYPES");

        // The refusal must not have moved the product.
        var current = await client.GetTicketingJsonAsync<ProductResponse>(
            $"/api/v1/products/{product.Id}",
            TestContext.Current.CancellationToken);

        current!.Status.ShouldBe(ProductStatus.Draft);
    }

    [Fact]
    public async Task Archive_ThenUpdate_Returns409()
    {
        var org = Guid.CreateVersion7();
        using var client = CreateClient(org);
        var venue = await CreateVenueAsync(client, "Archive Venue");
        var product = await CreateProductAsync(client, venue.Id, "To Be Archived");

        var archived = await client.PostAsync(
            $"/api/v1/products/{product.Id}/archive",
            content: null,
            TestContext.Current.CancellationToken);

        archived.StatusCode.ShouldBe(HttpStatusCode.OK);

        var archivedProduct = await archived.Content.ReadTicketingJsonAsync<ProductResponse>(
            TestContext.Current.CancellationToken);

        archivedProduct!.Status.ShouldBe(ProductStatus.Archived);

        using var update = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/products/{product.Id}")
        {
            Content = JsonContent.Create(new UpdateProductRequest("Renamed", null, 10)),
        };
        update.Headers.TryAddWithoutValidation("If-Match", archivedProduct.ETag);

        var response = await client.SendAsync(update, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(
            TestContext.Current.CancellationToken);

        problem!.Code.ShouldBe("PRODUCT_ARCHIVED");
    }

    [Fact]
    public async Task Archive_IsIdempotent()
    {
        var org = Guid.CreateVersion7();
        using var client = CreateClient(org);
        var venue = await CreateVenueAsync(client, "Twice Archived Venue");
        var product = await CreateProductAsync(client, venue.Id, "Archive Me Twice");

        var first = await client.PostAsync(
            $"/api/v1/products/{product.Id}/archive", null, TestContext.Current.CancellationToken);
        var second = await client.PostAsync(
            $"/api/v1/products/{product.Id}/archive", null, TestContext.Current.CancellationToken);

        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        second.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Update_WithoutIfMatch_Returns428()
    {
        var org = Guid.CreateVersion7();
        using var client = CreateClient(org);
        var venue = await CreateVenueAsync(client, "If-Match Venue");
        var product = await CreateProductAsync(client, venue.Id, "Needs If-Match");

        var response = await client.PutAsJsonAsync(
            $"/api/v1/products/{product.Id}",
            new UpdateProductRequest("No Header", null, 10),
            TestContext.Current.CancellationToken);

        ((int)response.StatusCode).ShouldBe(428);
    }

    [Fact]
    public async Task List_FiltersByVenueAndStatus()
    {
        var org = Guid.CreateVersion7();
        using var client = CreateClient(org);
        var venueA = await CreateVenueAsync(client, "Venue A");
        var venueB = await CreateVenueAsync(client, "Venue B");

        await CreateProductAsync(client, venueA.Id, "A1");
        await CreateProductAsync(client, venueA.Id, "A2");
        var archiveMe = await CreateProductAsync(client, venueB.Id, "B1");

        await client.PostAsync(
            $"/api/v1/products/{archiveMe.Id}/archive", null, TestContext.Current.CancellationToken);

        var byVenue = await client.GetTicketingJsonAsync<Page<ProductResponse>>(
            $"/api/v1/products?venueId={venueA.Id}",
            TestContext.Current.CancellationToken);

        byVenue!.Items.Count.ShouldBe(2);
        byVenue.Items.ShouldAllBe(p => p.VenueId == venueA.Id);

        var archived = await client.GetTicketingJsonAsync<Page<ProductResponse>>(
            "/api/v1/products?status=Archived",
            TestContext.Current.CancellationToken);

        archived!.Items.Count.ShouldBe(1);
        archived.Items[0].Id.ShouldBe(archiveMe.Id);
    }

    [Fact]
    public async Task Get_AnotherOrganizationsProduct_Returns404()
    {
        var owner = Guid.CreateVersion7();
        using var ownerClient = CreateClient(owner);
        var venue = await CreateVenueAsync(ownerClient, "Hidden Venue");
        var product = await CreateProductAsync(ownerClient, venue.Id, "Hidden Product");

        var stranger = Guid.CreateVersion7();
        using var strangerClient = CreateClient(stranger);

        var response = await strangerClient.GetAsync(
            $"/api/v1/products/{product.Id}",
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Create_WithoutRequiredRole_Returns403()
    {
        var org = Guid.CreateVersion7();
        using var manager = CreateClient(org);
        var venue = await CreateVenueAsync(manager, "Role Check Venue");

        using var gateStaff = _factory.CreateClient();
        gateStaff.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(organizationId: org, roles: [Roles.GateStaff]));

        var response = await gateStaff.PostAsJsonAsync(
            "/api/v1/products",
            new CreateProductRequest(venue.Id, "Forbidden", ProductKind.Event, null, 10),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    private static async Task<VenueResponse> CreateVenueAsync(HttpClient client, string name)
    {
        var response = await client.PostAsJsonAsync(
            "/api/v1/venues",
            new CreateVenueRequest(name, "UTC", 1000),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);

        return (await response.Content.ReadTicketingJsonAsync<VenueResponse>(
            TestContext.Current.CancellationToken))!;
    }

    private static async Task<ProductResponse> CreateProductAsync(HttpClient client, Guid venueId, string name)
    {
        var response = await client.PostAsJsonAsync(
            "/api/v1/products",
            new CreateProductRequest(venueId, name, ProductKind.Event, null, 100),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);

        return (await response.Content.ReadTicketingJsonAsync<ProductResponse>(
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
