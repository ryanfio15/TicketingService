using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Api.Authentication;
using Ticketing.Application.Inventory;
using Ticketing.Contracts;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Organizations;
using Ticketing.Infrastructure.Persistence;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Platform;

/// <summary>
/// The platform plane: every organization on the deployment, for whoever runs it (ADR 0031).
/// </summary>
/// <remarks>
/// Two things are under test here, and the second matters more than the first. One, that a
/// platform caller sees organizations it is not a member of — which is the feature. Two, that
/// nobody else does, including an <c>OrgAdmin</c>, which is the tenancy boundary and the thing
/// this endpoint is capable of breaking.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed partial class PlatformEndpointTests : IAsyncLifetime
{
    private readonly TicketingApiFactory _factory;

    public PlatformEndpointTests(DatabaseFixture fixture)
    {
        ArgumentNullException.ThrowIfNull(fixture);

        _factory = new TicketingApiFactory();
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task ListOrganizations_AsAnOrgAdmin_Is403()
    {
        // The case this endpoint exists to not allow. OrgAdmin is the most privileged role inside
        // an organization and it still stops at that organization's boundary; if this ever passes,
        // any tenant administrator can enumerate every customer on the deployment.
        using var client = CreateClient(Guid.CreateVersion7(), Roles.OrgAdmin);

        using var response = await client.GetAsync(
            new Uri("/api/v1/platform/organizations", UriKind.Relative),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ListOrganizations_WithoutAToken_Is401()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync(
            new Uri("/api/v1/platform/organizations", UriKind.Relative),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ListOrganizations_AsPlatformAdmin_SeesOrganizationsItIsNotAMemberOf()
    {
        // Two organizations created by two different tenants, then read by a platform caller whose
        // own org_id is a third value belonging to neither.
        var first = Guid.CreateVersion7();
        var second = Guid.CreateVersion7();

        await ProvisionAsync(first, "First Tenant");
        await ProvisionAsync(second, "Second Tenant");

        using var platform = CreatePlatformClient();

        var organizations = await platform.GetTicketingJsonAsync<IReadOnlyList<PlatformOrganizationResponse>>(
            "/api/v1/platform/organizations", TestContext.Current.CancellationToken);

        organizations.ShouldNotBeNull();
        organizations.ShouldContain(o => o.Id == first);
        organizations.ShouldContain(o => o.Id == second);
    }

    [Fact]
    public async Task ListVenuesAndProducts_AsPlatformAdmin_AreTiedToTheirOrganization()
    {
        var organization = Guid.CreateVersion7();
        var product = await ProvisionAsync(organization, "Tied Together");

        var other = Guid.CreateVersion7();
        await ProvisionAsync(other, "Somebody Else");

        using var platform = CreatePlatformClient();

        var venues = await platform.GetTicketingJsonAsync<IReadOnlyList<PlatformVenueResponse>>(
            $"/api/v1/platform/organizations/{organization}/venues",
            TestContext.Current.CancellationToken);

        var products = await platform.GetTicketingJsonAsync<IReadOnlyList<PlatformProductResponse>>(
            $"/api/v1/platform/organizations/{organization}/products",
            TestContext.Current.CancellationToken);

        venues!.Count.ShouldBe(1);
        venues[0].TimeZoneId.ShouldBe("America/New_York");

        products!.ShouldContain(p => p.Id == product.Id);

        // The other organization's product must not appear under this one. An endpoint that reads
        // past the tenant filter has to put the organization back into the predicate, and this is
        // what proves it did.
        var otherProducts = await platform.GetTicketingJsonAsync<IReadOnlyList<PlatformProductResponse>>(
            $"/api/v1/platform/organizations/{other}/products",
            TestContext.Current.CancellationToken);

        otherProducts!.ShouldNotContain(p => p.Id == product.Id);
    }

    [Fact]
    public async Task ListSlots_AsPlatformAdmin_ShowsWhatIsHeldAndSold()
    {
        var organization = Guid.CreateVersion7();
        var product = await ProvisionAsync(organization, "With Occurrences");

        using var platform = CreatePlatformClient();

        var slots = await platform.GetTicketingJsonAsync<IReadOnlyList<PlatformSlotResponse>>(
            $"/api/v1/platform/organizations/{organization}/products/{product.Id}/slots",
            TestContext.Current.CancellationToken);

        slots.ShouldNotBeNull();
        slots.ShouldNotBeEmpty();
        slots.ShouldAllBe(s => s.Status == "Scheduled");

        // Capacity comes from the product's default, and nothing has been bought yet.
        slots.ShouldAllBe(s => s.Capacity == 100);
        slots.ShouldAllBe(s => s.Sold == 0);
    }

    [Fact]
    public async Task ListSlots_WhenASlotHasAChannelAllotment_ReportsTheWholeSlot()
    {
        // A slot has a shared pool and, once a channel has an allotment, a pool per channel as
        // well. The allotment's units are carved out of the shared pool rather than added to it, so
        // the slot's capacity does not change -- and a platform screen that read one pool would say
        // it had, reporting a 100-unit slot as 60 or as 40 depending on which pool SQL Server
        // happened to return first.
        var organization = Guid.CreateVersion7();
        var product = await ProvisionAsync(organization, "With An Allotment");

        using var platform = CreatePlatformClient();

        var before = await platform.GetTicketingJsonAsync<IReadOnlyList<PlatformSlotResponse>>(
            $"/api/v1/platform/organizations/{organization}/products/{product.Id}/slots",
            TestContext.Current.CancellationToken);

        before.ShouldNotBeNull();
        before.ShouldNotBeEmpty();

        var slot = before[0];

        using var manager = CreateClient(organization, Roles.ProductManager);

        var allotment = await manager.PutAsJsonAsync(
            $"/api/v1/slots/{slot.Id}/allotments",
            new SetAllotmentRequest(Guid.CreateVersion7(), Units: 40),
            TestContext.Current.CancellationToken);

        allotment.StatusCode.ShouldBe(HttpStatusCode.OK);

        var after = await platform.GetTicketingJsonAsync<IReadOnlyList<PlatformSlotResponse>>(
            $"/api/v1/platform/organizations/{organization}/products/{product.Id}/slots",
            TestContext.Current.CancellationToken);

        var reported = after!.Single(s => s.Id == slot.Id);

        reported.Capacity.ShouldBe(100);
        reported.Held.ShouldBe(0);
        reported.Sold.ShouldBe(0);
    }

    [Fact]
    public async Task ListSlots_ForAProductOfAnotherOrganization_IsEmpty()
    {
        // Guessing a product id must not be enough: the organization in the route is part of the
        // query, not a label on it.
        var owner = Guid.CreateVersion7();
        var product = await ProvisionAsync(owner, "Not Yours");
        var stranger = Guid.CreateVersion7();

        using var platform = CreatePlatformClient();

        var slots = await platform.GetTicketingJsonAsync<IReadOnlyList<PlatformSlotResponse>>(
            $"/api/v1/platform/organizations/{stranger}/products/{product.Id}/slots",
            TestContext.Current.CancellationToken);

        slots!.ShouldBeEmpty();
    }

    [Fact]
    public void TheApiLayer_NeverBypassesTheTenantFilter()
    {
        // The boundary that can actually be broken by a request. Repositories in
        // Ticketing.Infrastructure do bypass the filter -- about twenty times, for the outbox, the
        // reconciler and cross-shard order tasks, all of which run with no request and so no
        // tenant. What must stay true is that nothing a controller reaches does it directly: a
        // cross-tenant read on a request path goes through IPlatformScope, behind a policy no
        // organization can be granted.
        var api = Path.Combine(SourceRoot(), "src", "Ticketing.Api");

        var offenders = Directory
            .EnumerateFiles(api, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(path => Bypass().IsMatch(File.ReadAllText(path)))
            .Select(Path.GetFileName)
            .ToArray();

        offenders.ShouldBeEmpty(
            "A controller or filter in Ticketing.Api bypasses the tenant query filter. Cross-tenant "
            + "reads belong behind IPlatformScope and the platform policy (ADR 0002 decision 3, "
            + "ADR 0031). Found in: " + string.Join(", ", offenders));
    }

    [GeneratedRegex(@"IgnoreQueryFilters\s*\(")]
    private static partial Regex Bypass();

    private static string SourceRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ticketing.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
               ?? throw new InvalidOperationException("Could not find the repository root.");
    }

    /// <summary>
    /// Provisions an organization, then creates a venue, a product and its slots inside it.
    /// </summary>
    /// <remarks>
    /// The organization row is written the way the seeder writes it — <c>Organization.Provision</c>
    /// through a context narrowed to that organization (ADR 0002) — because there is no endpoint
    /// that creates one and there is deliberately never going to be. Creating only the catalog
    /// data would have been enough for every other test in this suite, since the tenant filter
    /// governs reads rather than writes; it is not enough here, because this endpoint reads the
    /// Organizations table itself.
    /// </remarks>
    private async Task<ProductResponse> ProvisionAsync(Guid organizationId, string name)
    {
        await using (var context = new TicketingDbContext(
            _factory.Services.GetRequiredService<DbContextOptions<TicketingDbContext>>(),
            new PlatformTenantContext(organizationId)))
        {
            var organization = Organization.Provision(organizationId, name);
            organization.IsSuccess.ShouldBeTrue();

            context.Organizations.Add(organization.Value);
            await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        using var client = CreateClient(organizationId, Roles.ProductManager);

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

        var response = await product.Content.ReadTicketingJsonAsync<ProductResponse>(
            TestContext.Current.CancellationToken);

        var slots = await client.PostAsJsonAsync(
            $"/api/v1/products/{response!.Id}/slots",
            new CreateSlotsRequest(
                new DateOnly(2027, 5, 1),
                new DateOnly(2027, 5, 2),
                new TimeOnly(19, 0),
                new TimeOnly(19, 0),
                IntervalMinutes: 60,
                DurationMinutes: 90,
                DaysOfWeek: null,
                SalesOpenMinutesBeforeStart: null,
                SalesCloseMinutesBeforeStart: 0),
            TestContext.Current.CancellationToken);

        slots.StatusCode.ShouldBe(HttpStatusCode.Created);

        return response;
    }

    private HttpClient CreatePlatformClient()
    {
        // A platform caller's own organization is irrelevant: the policy is satisfied by the role,
        // and the data it may read is chosen per request. The token still carries one, because
        // every token this provider issues does.
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: Guid.CreateVersion7(),
                roles: [PlatformRoles.Administrator]));

        return client;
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
