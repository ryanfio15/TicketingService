using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Ticketing.Api.Authentication;
using Ticketing.Application.Catalog.Products;
using Ticketing.Application.Catalog.Slots;
using Ticketing.Application.Catalog.TicketTypes;
using Ticketing.Application.Catalog.Venues;
using Ticketing.Application.Common;
using Ticketing.Contracts;
using Ticketing.Domain.Catalog;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Api;

/// <summary>
/// Slot administration end to end: bulk creation from a recurrence rule, range reads and
/// corrections to one occurrence.
/// </summary>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class SlotsEndpointTests : IAsyncLifetime
{
    // Comfortably in the future, so slots created here count towards the publish gate however
    // long this suite takes to run.
    private static readonly DateOnly RunStart = new(2027, 6, 1);

    private readonly TicketingApiFactory _factory;

    public SlotsEndpointTests(DatabaseFixture fixture)
    {
        _factory = new TicketingApiFactory();
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Create_FromARecurrenceRule_CreatesTheWholeRun()
    {
        using var client = CreateClient(Guid.CreateVersion7());
        var product = await CreateProductAsync(client);

        // Three days of 09:00 to 11:00 every 30 minutes: five starts a day.
        var response = await client.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/slots",
            Rule(endDate: RunStart.AddDays(2)),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);

        var created = await response.Content.ReadTicketingJsonAsync<CreateSlotsResponse>(
            TestContext.Current.CancellationToken);

        created!.Created.ShouldBe(15);
        created.FirstStartsAt.ShouldBe(new DateTimeOffset(2027, 6, 1, 9, 0, 0, TimeSpan.Zero));
        created.LastStartsAt.ShouldBe(new DateTimeOffset(2027, 6, 3, 11, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task Create_InAVenueTimeZone_StoresUtcInstants()
    {
        // The venue is in New York, so a 09:00 local start on 1 June is 13:00 UTC (EDT).
        using var client = CreateClient(Guid.CreateVersion7());
        var product = await CreateProductAsync(client, timeZone: "America/New_York");

        var response = await client.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/slots",
            Rule(firstStart: new TimeOnly(9, 0), lastStart: new TimeOnly(9, 0), intervalMinutes: 0),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);

        var created = await response.Content.ReadTicketingJsonAsync<CreateSlotsResponse>(
            TestContext.Current.CancellationToken);

        created!.FirstStartsAt.ShouldBe(new DateTimeOffset(2027, 6, 1, 13, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task Create_TwiceOverTheSameRange_Returns409WithoutDoublingTheRun()
    {
        // The hazard this guards: an operator submitting the same rule twice would otherwise
        // get two slots at every start time.
        using var client = CreateClient(Guid.CreateVersion7());
        var product = await CreateProductAsync(client);

        var first = await client.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/slots",
            Rule(),
            TestContext.Current.CancellationToken);

        first.StatusCode.ShouldBe(HttpStatusCode.Created);

        var second = await client.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/slots",
            Rule(),
            TestContext.Current.CancellationToken);

        second.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await second.Content.ReadTicketingJsonAsync<ProblemDocument>(
            TestContext.Current.CancellationToken);

        problem!.Code.ShouldBe("SLOT_ALREADY_EXISTS");

        var page = await client.GetTicketingJsonAsync<Page<SlotResponse>>(
            $"/api/v1/products/{product.Id}/slots",
            TestContext.Current.CancellationToken);

        page!.Items.Count.ShouldBe(5);
    }

    [Fact]
    public async Task Create_WithARuleExceedingTheCeiling_Returns422()
    {
        using var client = CreateClient(Guid.CreateVersion7());
        var product = await CreateProductAsync(client);

        var response = await client.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/slots",
            Rule(
                endDate: RunStart.AddDays(300),
                firstStart: new TimeOnly(0, 0),
                lastStart: new TimeOnly(23, 0),
                intervalMinutes: 15),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(
            TestContext.Current.CancellationToken);

        problem!.Code.ShouldBe("SLOT_BATCH_TOO_LARGE");
    }

    [Fact]
    public async Task Create_OnAnArchivedProduct_Returns409()
    {
        using var client = CreateClient(Guid.CreateVersion7());
        var product = await CreateProductAsync(client);

        await client.PostAsync(
            $"/api/v1/products/{product.Id}/archive", null, TestContext.Current.CancellationToken);

        var response = await client.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/slots",
            Rule(),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(
            TestContext.Current.CancellationToken);

        problem!.Code.ShouldBe("PRODUCT_ARCHIVED");
    }

    [Fact]
    public async Task Create_OnAnotherOrganizationsProduct_Returns404()
    {
        using var ownerClient = CreateClient(Guid.CreateVersion7());
        var product = await CreateProductAsync(ownerClient);

        using var strangerClient = CreateClient(Guid.CreateVersion7());

        var response = await strangerClient.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/slots",
            Rule(),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task List_FiltersByRangeAndReturnsStartOrder()
    {
        using var client = CreateClient(Guid.CreateVersion7());
        var product = await CreateProductAsync(client);

        await client.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/slots",
            Rule(endDate: RunStart.AddDays(4)),
            TestContext.Current.CancellationToken);

        var from = new DateTimeOffset(2027, 6, 3, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2027, 6, 4, 0, 0, 0, TimeSpan.Zero);

        var page = await client.GetTicketingJsonAsync<Page<SlotResponse>>(
            $"/api/v1/products/{product.Id}/slots?from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}",
            TestContext.Current.CancellationToken);

        // One day's worth: 09:00 to 11:00 every 30 minutes.
        page!.Items.Count.ShouldBe(5);
        page.Items.ShouldAllBe(s => s.StartsAt >= from && s.StartsAt < to);
        page.Items.Select(s => s.StartsAt).ShouldBe(page.Items.Select(s => s.StartsAt).OrderBy(s => s));
    }

    [Fact]
    public async Task List_PagesForwardWithoutRepeatingOrSkipping()
    {
        using var client = CreateClient(Guid.CreateVersion7());
        var product = await CreateProductAsync(client);

        await client.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/slots",
            Rule(endDate: RunStart.AddDays(2)),
            TestContext.Current.CancellationToken);

        var seen = new List<Guid>();
        string? cursor = null;

        do
        {
            var url = $"/api/v1/products/{product.Id}/slots?limit=4"
                + (cursor is null ? string.Empty : $"&cursor={Uri.EscapeDataString(cursor)}");

            var page = await client.GetTicketingJsonAsync<Page<SlotResponse>>(
                url, TestContext.Current.CancellationToken);

            seen.AddRange(page!.Items.Select(s => s.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        seen.Count.ShouldBe(15);
        seen.Distinct().Count().ShouldBe(15);
    }

    [Fact]
    public async Task Update_MovesOneOccurrence()
    {
        using var client = CreateClient(Guid.CreateVersion7());
        var product = await CreateProductAsync(client);
        var slot = await FirstSlotAsync(client, product.Id);

        var moved = slot.StartsAt.AddHours(3);

        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/slots/{slot.Id}")
        {
            Content = JsonContent.Create(
                new UpdateSlotRequest(moved, moved.AddHours(1), null, moved)),
        };
        request.Headers.TryAddWithoutValidation("If-Match", slot.ETag);

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var updated = await response.Content.ReadTicketingJsonAsync<SlotResponse>(
            TestContext.Current.CancellationToken);

        updated!.StartsAt.ShouldBe(moved);
    }

    [Fact]
    public async Task Update_WithoutIfMatch_Returns428()
    {
        using var client = CreateClient(Guid.CreateVersion7());
        var product = await CreateProductAsync(client);
        var slot = await FirstSlotAsync(client, product.Id);

        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/slots/{slot.Id}")
        {
            Content = JsonContent.Create(
                new UpdateSlotRequest(slot.StartsAt, slot.EndsAt, null, slot.SalesCloseAt)),
        };

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        ((int)response.StatusCode).ShouldBe(428);
    }

    [Fact]
    public async Task Update_WithSalesClosingAfterTheSlotEnds_Returns422()
    {
        using var client = CreateClient(Guid.CreateVersion7());
        var product = await CreateProductAsync(client);
        var slot = await FirstSlotAsync(client, product.Id);

        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/slots/{slot.Id}")
        {
            Content = JsonContent.Create(new UpdateSlotRequest(
                slot.StartsAt,
                slot.EndsAt,
                null,
                slot.EndsAt.AddHours(1))),
        };
        request.Headers.TryAddWithoutValidation("If-Match", slot.ETag);

        var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(
            TestContext.Current.CancellationToken);

        problem!.Code.ShouldBe("SLOT_SALES_WINDOW_INVALID");
    }

    [Fact]
    public async Task Get_AnotherOrganizationsSlot_Returns404()
    {
        using var ownerClient = CreateClient(Guid.CreateVersion7());
        var product = await CreateProductAsync(ownerClient);
        var slot = await FirstSlotAsync(ownerClient, product.Id);

        using var strangerClient = CreateClient(Guid.CreateVersion7());

        var response = await strangerClient.GetAsync(
            $"/api/v1/slots/{slot.Id}", TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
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
            $"/api/v1/products/{product.Id}/slots",
            Rule(),
            TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    /// <summary>
    /// The M2 exit criterion: a product created, configured and published through the API.
    /// </summary>
    [Fact]
    public async Task ProductLifecycle_CreateConfigureThenPublish_Succeeds()
    {
        using var client = CreateClient(Guid.CreateVersion7());

        // 1. A venue.
        var venue = await client.PostAsJsonAsync(
            "/api/v1/venues",
            new CreateVenueRequest("Lifecycle Venue", "America/New_York", 500),
            TestContext.Current.CancellationToken);

        venue.StatusCode.ShouldBe(HttpStatusCode.Created);
        var venueId = (await venue.Content.ReadTicketingJsonAsync<VenueResponse>(
            TestContext.Current.CancellationToken))!.Id;

        // 2. A product, which starts in Draft.
        var created = await client.PostAsJsonAsync(
            "/api/v1/products",
            new CreateProductRequest(venueId, "Lifecycle Show", ProductKind.Event, "Nightly", 200),
            TestContext.Current.CancellationToken);

        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        var product = (await created.Content.ReadTicketingJsonAsync<ProductResponse>(
            TestContext.Current.CancellationToken))!;

        product.Status.ShouldBe(ProductStatus.Draft);

        // 3. Publishing is refused while it is unconfigured.
        var premature = await client.PostAsync(
            $"/api/v1/products/{product.Id}/publish", null, TestContext.Current.CancellationToken);

        premature.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        // 4. A priced ticket type.
        var ticketType = await client.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/ticket-types",
            new CreateTicketTypeRequest("ADULT", "Adult", new MoneyDto("45.00", "USD"), 1, 8),
            TestContext.Current.CancellationToken);

        ticketType.StatusCode.ShouldBe(HttpStatusCode.Created);

        // 5. Slots, from a recurrence rule.
        var slots = await client.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/slots",
            Rule(endDate: RunStart.AddDays(6)),
            TestContext.Current.CancellationToken);

        slots.StatusCode.ShouldBe(HttpStatusCode.Created);
        (await slots.Content.ReadTicketingJsonAsync<CreateSlotsResponse>(
            TestContext.Current.CancellationToken))!.Created.ShouldBe(35);

        // 6. Publish now passes every rule in spec 12.6.
        var published = await client.PostAsync(
            $"/api/v1/products/{product.Id}/publish", null, TestContext.Current.CancellationToken);

        published.StatusCode.ShouldBe(HttpStatusCode.OK);

        (await published.Content.ReadTicketingJsonAsync<ProductResponse>(
            TestContext.Current.CancellationToken))!.Status.ShouldBe(ProductStatus.Published);

        // 7. And it reads back published.
        var readBack = await client.GetTicketingJsonAsync<ProductResponse>(
            $"/api/v1/products/{product.Id}", TestContext.Current.CancellationToken);

        readBack!.Status.ShouldBe(ProductStatus.Published);
    }

    [Fact]
    public async Task Publish_WhenEverySlotIsInThePast_RefusesOnTheSlotRule()
    {
        // A run that has already happened is not something a buyer can be sold.
        using var client = CreateClient(Guid.CreateVersion7());
        var product = await CreateProductAsync(client);

        await client.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/ticket-types",
            new CreateTicketTypeRequest("ADULT", "Adult", new MoneyDto("25.00", "USD"), 1, 10),
            TestContext.Current.CancellationToken);

        await client.PostAsJsonAsync(
            $"/api/v1/products/{product.Id}/slots",
            Rule(startDate: new DateOnly(2020, 6, 1), endDate: new DateOnly(2020, 6, 2)),
            TestContext.Current.CancellationToken);

        var response = await client.PostAsync(
            $"/api/v1/products/{product.Id}/publish", null, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(
            TestContext.Current.CancellationToken);

        problem!.Code.ShouldBe("PRODUCT_NOT_SELLABLE_NO_FUTURE_SLOTS");
    }

    private static CreateSlotsRequest Rule(
        DateOnly? startDate = null,
        DateOnly? endDate = null,
        TimeOnly? firstStart = null,
        TimeOnly? lastStart = null,
        int intervalMinutes = 30) =>
        new(
            startDate ?? RunStart,
            endDate ?? startDate ?? RunStart,
            firstStart ?? new TimeOnly(9, 0),
            lastStart ?? new TimeOnly(11, 0),
            intervalMinutes,
            DurationMinutes: 60,
            DaysOfWeek: null,
            SalesOpenMinutesBeforeStart: null,
            SalesCloseMinutesBeforeStart: 0);

    private static async Task<SlotResponse> FirstSlotAsync(HttpClient client, Guid productId)
    {
        var created = await client.PostAsJsonAsync(
            $"/api/v1/products/{productId}/slots",
            Rule(),
            TestContext.Current.CancellationToken);

        created.StatusCode.ShouldBe(HttpStatusCode.Created);

        var page = await client.GetTicketingJsonAsync<Page<SlotResponse>>(
            $"/api/v1/products/{productId}/slots?limit=1",
            TestContext.Current.CancellationToken);

        return page!.Items[0];
    }

    private static async Task<ProductResponse> CreateProductAsync(
        HttpClient client,
        string timeZone = "UTC")
    {
        var venue = await client.PostAsJsonAsync(
            "/api/v1/venues",
            new CreateVenueRequest($"Slot Venue {Guid.CreateVersion7()}", timeZone, 1000),
            TestContext.Current.CancellationToken);

        venue.StatusCode.ShouldBe(HttpStatusCode.Created);

        var venueId = (await venue.Content.ReadTicketingJsonAsync<VenueResponse>(
            TestContext.Current.CancellationToken))!.Id;

        var response = await client.PostAsJsonAsync(
            "/api/v1/products",
            new CreateProductRequest(venueId, "Slot Product", ProductKind.Event, null, 100),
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
