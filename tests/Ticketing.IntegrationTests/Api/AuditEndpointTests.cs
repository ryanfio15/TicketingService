using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Ticketing.Api.Authentication;
using Ticketing.Application.Auditing;
using Ticketing.Application.Catalog.Products;
using Ticketing.Application.Catalog.Venues;
using Ticketing.Application.Common;
using Ticketing.Contracts;
using Ticketing.Domain.Catalog;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Api;

/// <summary>
/// The audit trail read endpoint. Proves that the actions taken elsewhere in M2 actually leave
/// a trail an administrator can read back (CLAUDE.md invariant 9).
/// </summary>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class AuditEndpointTests : IAsyncLifetime
{
    private readonly TicketingApiFactory _factory;

    public AuditEndpointTests(DatabaseFixture fixture)
    {
        _factory = new TicketingApiFactory();
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task List_AfterAProductIsCreated_ShowsTheTrailWithTheActor()
    {
        var org = Guid.CreateVersion7();
        using var admin = CreateClient(org, Roles.OrgAdmin, Roles.ProductManager);

        var product = await CreateProductAsync(admin);

        var page = await admin.GetTicketingJsonAsync<Page<AuditEntryResponse>>(
            $"/api/v1/audit?entity=Product&entityId={product.Id}",
            TestContext.Current.CancellationToken);

        page!.Items.Count.ShouldBe(1);

        var entry = page.Items[0];
        entry.EntityName.ShouldBe("Product");
        entry.EntityId.ShouldBe(product.Id.ToString());
        entry.Action.ShouldBe("Created");
        entry.After.ShouldNotBeNull();

        // The actor is the token's subject, so the trail names who did it.
        entry.ActorId.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task List_AfterPublishing_RecordsEachActionNewestFirst()
    {
        var org = Guid.CreateVersion7();
        using var admin = CreateClient(org, Roles.OrgAdmin, Roles.ProductManager);

        var product = await CreateProductAsync(admin);

        await admin.PostAsync(
            $"/api/v1/products/{product.Id}/archive", null, TestContext.Current.CancellationToken);

        var page = await admin.GetTicketingJsonAsync<Page<AuditEntryResponse>>(
            $"/api/v1/audit?entity=Product&entityId={product.Id}",
            TestContext.Current.CancellationToken);

        page!.Items.Count.ShouldBe(2);

        // Newest first: the archive, then the create.
        page.Items[0].Action.ShouldBe("Archived");
        page.Items[1].Action.ShouldBe("Created");

        // The archive entry carries both sides of the change.
        page.Items[0].Before.ShouldNotBeNull();
        page.Items[0].After.ShouldNotBeNull();
        page.Items[0].Before!.ShouldContain("Draft");
        page.Items[0].After!.ShouldContain("Archived");
    }

    [Fact]
    public async Task List_WithEntityIdButNoEntity_Returns422()
    {
        // An id alone could match rows of a different entity type.
        using var admin = CreateClient(Guid.CreateVersion7(), Roles.OrgAdmin);

        var response = await admin.GetAsync(
            $"/api/v1/audit?entityId={Guid.CreateVersion7()}",
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(
            TestContext.Current.CancellationToken);

        problem!.Code.ShouldBe("AUDIT_ENTITY_REQUIRED_WITH_ID");
    }

    [Fact]
    public async Task List_DoesNotShowAnotherOrganizationsTrail()
    {
        // The audit log is tenant-scoped by the same global query filter as everything else.
        var owner = Guid.CreateVersion7();
        using var ownerClient = CreateClient(owner, Roles.OrgAdmin, Roles.ProductManager);
        var product = await CreateProductAsync(ownerClient);

        using var stranger = CreateClient(Guid.CreateVersion7(), Roles.OrgAdmin);

        var page = await stranger.GetTicketingJsonAsync<Page<AuditEntryResponse>>(
            $"/api/v1/audit?entity=Product&entityId={product.Id}",
            TestContext.Current.CancellationToken);

        page!.Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task List_WithoutOrgAdmin_Returns403()
    {
        // A product manager can change products but must not read who else changed what.
        var org = Guid.CreateVersion7();
        using var manager = CreateClient(org, Roles.ProductManager);

        var response = await manager.GetAsync(
            "/api/v1/audit", TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task List_FiltersByEntityType()
    {
        var org = Guid.CreateVersion7();
        using var admin = CreateClient(org, Roles.OrgAdmin, Roles.ProductManager);

        await CreateProductAsync(admin);

        var venues = await admin.GetTicketingJsonAsync<Page<AuditEntryResponse>>(
            "/api/v1/audit?entity=Venue", TestContext.Current.CancellationToken);

        venues!.Items.ShouldNotBeEmpty();
        venues.Items.ShouldAllBe(e => e.EntityName == "Venue");
    }

    [Fact]
    public async Task List_PagesWithoutRepeatingOrSkipping()
    {
        var org = Guid.CreateVersion7();
        using var admin = CreateClient(org, Roles.OrgAdmin, Roles.ProductManager);

        // Six audited actions: three venues and three products.
        for (var i = 0; i < 3; i++)
        {
            await CreateProductAsync(admin);
        }

        var seen = new List<Guid>();
        string? cursor = null;

        do
        {
            var url = "/api/v1/audit?limit=2"
                + (cursor is null ? string.Empty : $"&cursor={Uri.EscapeDataString(cursor)}");

            var page = await admin.GetTicketingJsonAsync<Page<AuditEntryResponse>>(
                url, TestContext.Current.CancellationToken);

            seen.AddRange(page!.Items.Select(e => e.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        seen.Count.ShouldBe(6);
        seen.Distinct().Count().ShouldBe(6);
    }

    private static async Task<ProductResponse> CreateProductAsync(HttpClient client)
    {
        var venue = await client.PostAsJsonAsync(
            "/api/v1/venues",
            new CreateVenueRequest($"Audit Venue {Guid.CreateVersion7()}", "UTC", 100),
            TestContext.Current.CancellationToken);

        venue.StatusCode.ShouldBe(HttpStatusCode.Created);

        var venueId = (await venue.Content.ReadTicketingJsonAsync<VenueResponse>(
            TestContext.Current.CancellationToken))!.Id;

        var response = await client.PostAsJsonAsync(
            "/api/v1/products",
            new CreateProductRequest(venueId, "Audited Product", ProductKind.Event, null, 10),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);

        return (await response.Content.ReadTicketingJsonAsync<ProductResponse>(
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

    private sealed record ProblemDocument(string? Code, string? TraceId, int? Status);
}
