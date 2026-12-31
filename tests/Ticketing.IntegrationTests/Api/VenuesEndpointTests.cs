using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Ticketing.Api.Authentication;
using Ticketing.Application.Catalog.Venues;
using Ticketing.Application.Common;
using Ticketing.Contracts;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Api;

/// <summary>
/// Venue administration end to end: the real pipeline, real authorization, real SQL Server.
/// </summary>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class VenuesEndpointTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;

    public VenuesEndpointTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
        _factory = new TicketingApiFactory();
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Create_WithProductManagerRole_Returns201WithETagAndLocation()
    {
        var organizationId = Guid.CreateVersion7();
        using var client = CreateClient(organizationId, Roles.ProductManager);

        var response = await client.PostAsJsonAsync(
            "/api/v1/venues",
            new CreateVenueRequest("Grand Theatre", "America/New_York", 500),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        response.Headers.Location.ShouldNotBeNull();
        response.Headers.ETag.ShouldNotBeNull();

        var venue = await response.Content.ReadTicketingJsonAsync<VenueResponse>(
            TestContext.Current.CancellationToken);

        venue.ShouldNotBeNull();
        venue.Name.ShouldBe("Grand Theatre");
        venue.TimeZoneId.ShouldBe("America/New_York");
        venue.MaxCapacity.ShouldBe(500);
        venue.ETag.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task Create_WithoutRequiredRole_Returns403()
    {
        // Authentication is not authorization: a valid token with the wrong role must not
        // reach the use case.
        var organizationId = Guid.CreateVersion7();
        using var client = CreateClient(organizationId, Roles.GateStaff);

        var response = await client.PostAsJsonAsync(
            "/api/v1/venues",
            new CreateVenueRequest("Gate Staff Venue", "UTC", 10),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Create_WithNoToken_Returns401()
    {
        using var client = _factory.CreateClient();

        var response = await client.PostAsJsonAsync(
            "/api/v1/venues",
            new CreateVenueRequest("Anonymous Venue", "UTC", 10),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Create_WithUnknownTimeZone_Returns422WithErrorCode()
    {
        var organizationId = Guid.CreateVersion7();
        using var client = CreateClient(organizationId, Roles.ProductManager);

        var response = await client.PostAsJsonAsync(
            "/api/v1/venues",
            new CreateVenueRequest("Nowhere", "Mars/Olympus_Mons", 10),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(
            TestContext.Current.CancellationToken);

        problem.ShouldNotBeNull();
        problem.Code.ShouldBe("VENUE_TIMEZONE_INVALID");
        problem.TraceId.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task Create_WithDuplicateName_Returns409()
    {
        var organizationId = Guid.CreateVersion7();
        using var client = CreateClient(organizationId, Roles.ProductManager);
        var request = new CreateVenueRequest("The Only One", "UTC", 100);

        var first = await client.PostAsJsonAsync("/api/v1/venues", request, TestContext.Current.CancellationToken);
        var second = await client.PostAsJsonAsync("/api/v1/venues", request, TestContext.Current.CancellationToken);

        first.StatusCode.ShouldBe(HttpStatusCode.Created);
        second.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Get_AnotherOrganizationsVenue_Returns404NotForbidden()
    {
        // Invariant 7. A 403 would confirm the id exists, letting a caller enumerate other
        // tenants' ids; 404 makes present and absent indistinguishable (spec section 5).
        var owner = Guid.CreateVersion7();
        var stranger = Guid.CreateVersion7();

        using var ownerClient = CreateClient(owner, Roles.ProductManager);
        var created = await ownerClient.PostAsJsonAsync(
            "/api/v1/venues",
            new CreateVenueRequest("Private Venue", "UTC", 50),
            TestContext.Current.CancellationToken);

        var venue = await created.Content.ReadTicketingJsonAsync<VenueResponse>(
            TestContext.Current.CancellationToken);

        using var strangerClient = CreateClient(stranger, Roles.ProductManager);
        var response = await strangerClient.GetAsync(
            $"/api/v1/venues/{venue!.Id}",
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Update_WithCurrentETag_Succeeds()
    {
        var organizationId = Guid.CreateVersion7();
        using var client = CreateClient(organizationId, Roles.ProductManager);

        var created = await client.PostAsJsonAsync(
            "/api/v1/venues",
            new CreateVenueRequest("Before Rename", "UTC", 100),
            TestContext.Current.CancellationToken);

        var venue = await created.Content.ReadTicketingJsonAsync<VenueResponse>(
            TestContext.Current.CancellationToken);

        using var update = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/venues/{venue!.Id}")
        {
            Content = JsonContent.Create(new UpdateVenueRequest("After Rename", 250)),
        };
        update.Headers.TryAddWithoutValidation("If-Match", venue.ETag);

        var response = await client.SendAsync(update, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var updated = await response.Content.ReadTicketingJsonAsync<VenueResponse>(
            TestContext.Current.CancellationToken);

        updated.ShouldNotBeNull();
        updated.Name.ShouldBe("After Rename");
        updated.MaxCapacity.ShouldBe(250);

        // The row version moved, so the old token must no longer work.
        updated.ETag.ShouldNotBe(venue.ETag);
    }

    [Fact]
    public async Task Update_WithoutIfMatch_Returns428()
    {
        var organizationId = Guid.CreateVersion7();
        using var client = CreateClient(organizationId, Roles.ProductManager);

        var created = await client.PostAsJsonAsync(
            "/api/v1/venues",
            new CreateVenueRequest("Needs If-Match", "UTC", 100),
            TestContext.Current.CancellationToken);

        var venue = await created.Content.ReadTicketingJsonAsync<VenueResponse>(
            TestContext.Current.CancellationToken);

        var response = await client.PutAsJsonAsync(
            $"/api/v1/venues/{venue!.Id}",
            new UpdateVenueRequest("No Header", 120),
            TestContext.Current.CancellationToken);

        ((int)response.StatusCode).ShouldBe(428);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(
            TestContext.Current.CancellationToken);

        problem!.Code.ShouldBe("IF_MATCH_REQUIRED");
    }

    [Fact]
    public async Task Update_WithStaleETag_Returns412AndDoesNotApply()
    {
        var organizationId = Guid.CreateVersion7();
        using var client = CreateClient(organizationId, Roles.ProductManager);

        var created = await client.PostAsJsonAsync(
            "/api/v1/venues",
            new CreateVenueRequest("Contested Venue", "UTC", 100),
            TestContext.Current.CancellationToken);

        var venue = await created.Content.ReadTicketingJsonAsync<VenueResponse>(
            TestContext.Current.CancellationToken);

        // First editor wins.
        using var firstEdit = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/venues/{venue!.Id}")
        {
            Content = JsonContent.Create(new UpdateVenueRequest("First Writer", 150)),
        };
        firstEdit.Headers.TryAddWithoutValidation("If-Match", venue.ETag);
        await client.SendAsync(firstEdit, TestContext.Current.CancellationToken);

        // Second editor still holds the original token.
        using var secondEdit = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/venues/{venue.Id}")
        {
            Content = JsonContent.Create(new UpdateVenueRequest("Second Writer", 999)),
        };
        secondEdit.Headers.TryAddWithoutValidation("If-Match", venue.ETag);

        var response = await client.SendAsync(secondEdit, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);

        // The losing write must not have applied.
        var current = await client.GetTicketingJsonAsync<VenueResponse>(
            $"/api/v1/venues/{venue.Id}",
            TestContext.Current.CancellationToken);

        current!.Name.ShouldBe("First Writer");
        current.MaxCapacity.ShouldBe(150);
    }

    [Fact]
    public async Task List_PagesWithCursorAndNeverRepeatsAnItem()
    {
        var organizationId = Guid.CreateVersion7();
        using var client = CreateClient(organizationId, Roles.ProductManager);

        for (var i = 0; i < 5; i++)
        {
            await client.PostAsJsonAsync(
                "/api/v1/venues",
                new CreateVenueRequest($"Paged Venue {i}", "UTC", 10 + i),
                TestContext.Current.CancellationToken);
        }

        var seen = new List<Guid>();
        string? cursor = null;

        do
        {
            var url = cursor is null
                ? "/api/v1/venues?limit=2"
                : $"/api/v1/venues?limit=2&cursor={Uri.EscapeDataString(cursor)}";

            var page = await client.GetTicketingJsonAsync<Page<VenueResponse>>(
                url,
                TestContext.Current.CancellationToken);

            page.ShouldNotBeNull();
            page.Items.Count.ShouldBeLessThanOrEqualTo(2);

            seen.AddRange(page.Items.Select(v => v.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        seen.Count.ShouldBe(5);
        seen.Distinct().Count().ShouldBe(5);
    }

    [Fact]
    public async Task List_WithLimitAboveMaximum_ClampsInsteadOfFailing()
    {
        var organizationId = Guid.CreateVersion7();
        using var client = CreateClient(organizationId, Roles.ProductManager);

        var response = await client.GetAsync(
            "/api/v1/venues?limit=5000",
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task List_WithMalformedCursor_Returns422()
    {
        var organizationId = Guid.CreateVersion7();
        using var client = CreateClient(organizationId, Roles.ProductManager);

        var response = await client.GetAsync(
            "/api/v1/venues?cursor=not-a-real-cursor",
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(
            TestContext.Current.CancellationToken);

        problem!.Code.ShouldBe("PAGINATION_CURSOR_INVALID");
    }

    [Fact]
    public async Task Create_WritesAnAuditRowNamingTheActor()
    {
        // Invariant 9: a capacity-bearing change must be attributable.
        var organizationId = Guid.CreateVersion7();
        using var client = CreateClient(organizationId, Roles.ProductManager);

        var created = await client.PostAsJsonAsync(
            "/api/v1/venues",
            new CreateVenueRequest("Audited Venue", "UTC", 42),
            TestContext.Current.CancellationToken);

        var venue = await created.Content.ReadTicketingJsonAsync<VenueResponse>(
            TestContext.Current.CancellationToken);

        await using var context = _fixture.CreateContext(
            new TestTenantContext { OrganizationId = organizationId });

        var audit = await context.AuditEntries
            .AsNoTracking()
            .SingleAsync(
                a => a.EntityId == venue!.Id.ToString(),
                TestContext.Current.CancellationToken);

        audit.EntityName.ShouldBe("Venue");
        audit.Action.ShouldBe("Created");
        audit.ActorId.ShouldNotBe(HttpContextCurrentActor.UnknownActorId);
        audit.After.ShouldNotBeNull();
        audit.After.ShouldContain("Audited Venue");
    }

    [Fact]
    public async Task Update_WritesAnAuditRowWithBeforeAndAfter()
    {
        var organizationId = Guid.CreateVersion7();
        using var client = CreateClient(organizationId, Roles.ProductManager);

        var created = await client.PostAsJsonAsync(
            "/api/v1/venues",
            new CreateVenueRequest("Capacity Before", "UTC", 100),
            TestContext.Current.CancellationToken);

        var venue = await created.Content.ReadTicketingJsonAsync<VenueResponse>(
            TestContext.Current.CancellationToken);

        using var update = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/venues/{venue!.Id}")
        {
            Content = JsonContent.Create(new UpdateVenueRequest("Capacity After", 777)),
        };
        update.Headers.TryAddWithoutValidation("If-Match", venue.ETag);
        await client.SendAsync(update, TestContext.Current.CancellationToken);

        await using var context = _fixture.CreateContext(
            new TestTenantContext { OrganizationId = organizationId });

        var audit = await context.AuditEntries
            .AsNoTracking()
            .Where(a => a.EntityId == venue.Id.ToString() && a.Action == "Updated")
            .SingleAsync(TestContext.Current.CancellationToken);

        audit.Before.ShouldNotBeNull();
        audit.Before.ShouldContain("100");
        audit.After.ShouldNotBeNull();
        audit.After.ShouldContain("777");
    }

    private HttpClient CreateClient(Guid organizationId, params string[] roles)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(organizationId: organizationId, roles: roles));

        return client;
    }

    /// <summary>Minimal shape for reading the RFC 9457 extensions the API guarantees.</summary>
    private sealed record ProblemDocument(string? Code, string? TraceId, int? Status);
}
