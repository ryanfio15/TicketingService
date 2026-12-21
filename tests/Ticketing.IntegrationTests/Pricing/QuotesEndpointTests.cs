using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Ticketing.Api.Authentication;
using Ticketing.Application.Pricing;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Common;
using Ticketing.Domain.Pricing;
using Ticketing.Domain.Venues;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Pricing;

/// <summary>
/// Quotes and pricing rules end to end: the real pipeline, real rules from SQL, real tax
/// (spec sections 4 and 7).
/// </summary>
/// <remarks>
/// The engine's arithmetic is covered exhaustively by unit tests. What these add is everything the
/// engine deliberately cannot see: rules loaded from the database, the channel taken from the
/// token, tax applied outside the pure pipeline, and the money wire format.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class QuotesEndpointTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly Guid _organizationId = Guid.CreateVersion7();

    private Guid _productId;
    private Guid _slotId;
    private Guid _adultId;

    public QuotesEndpointTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
        _factory = new TicketingApiFactory();
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
        _factory.ConfigurationOverrides["Tax:Rates:US-NY"] = "8.875";
    }

    public async ValueTask InitializeAsync() => await SeedAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Quote_WithNoRules_ReturnsTheBasePriceAsAStringAmount()
    {
        using var client = CreateClient();

        var response = await client.PostAsJsonAsync(
            "/api/v1/quotes",
            new QuoteRequest([new QuoteLineRequest(_slotId, _adultId, 2)]),
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        var quote = await response.Content.ReadTicketingJsonAsync<QuoteResponse>(Token);

        // The seeded venue is in a taxed jurisdiction, so even a rule-free quote has two
        // components: 25.00 base, plus 8.875% = 2.21875 rounded away from zero to 2.22.
        quote!.Total.Amount.ShouldBe("54.44", "money crosses the wire as a string");
        quote.Total.Currency.ShouldBe("USD");
        quote.Lines.Single().UnitPrice.Amount.ShouldBe("27.22");
        quote.Lines.Single().Breakdown[0].Amount.Amount.ShouldBe("25.00");
    }

    [Fact]
    public async Task Quote_AppliesARuleStoredInTheDatabase()
    {
        await AddRuleAsync(PricingStage.Date, PriceRuleKind.Percentage, -20m, "Early bird");

        using var client = CreateClient();

        var quote = await QuoteAsync(client, quantity: 1);

        var line = quote.Lines.Single();

        // 25.00 less 20% is 20.00, then 8.875% tax = 1.775 -> 1.78 away from zero.
        line.Breakdown.ShouldContain(component => component.Label == "Early bird");
        line.Breakdown.Single(c => c.Label == "Early bird").Amount.Amount.ShouldBe("-5.00");
        line.UnitPrice.Amount.ShouldBe("21.78");
    }

    [Fact]
    public async Task Quote_AppliesTaxLastAndReportsItsSource()
    {
        // Tax runs outside the pure engine because it may be a network call (ADR 0005). The
        // source travels with the quote so a reconciler can tell a service figure from a fallback.
        await AddRuleAsync(PricingStage.Fees, PriceRuleKind.FixedAmount, 5m, "Service fee", "USD");

        using var client = CreateClient();

        var quote = await QuoteAsync(client, quantity: 1);
        var breakdown = quote.Lines.Single().Breakdown;

        breakdown[^1].Stage.ShouldBe(PricingStage.Tax, "tax is the last stage");

        // 25.00 + 5.00 fee = 30.00, taxed at 8.875% = 2.6625 -> 2.66 away from zero.
        breakdown[^1].Amount.Amount.ShouldBe("2.66");
        quote.Lines.Single().UnitPrice.Amount.ShouldBe("32.66");
        quote.TaxSource.ShouldBe(TaxSource.ConfiguredRate);
    }

    [Fact]
    public async Task Quote_ForAVenueWithNoJurisdiction_AddsNoTaxLine()
    {
        // Untaxed is a real configuration, not a failure. Refusing to quote would make an
        // unconfigured venue unsellable rather than visibly untaxed.
        await ClearJurisdictionAsync();

        using var client = CreateClient();

        var quote = await QuoteAsync(client, quantity: 1);

        quote.Lines.Single().Breakdown.ShouldNotContain(c => c.Stage == PricingStage.Tax);
        quote.TaxSource.ShouldBeNull();
    }

    [Fact]
    public async Task Quote_OnlyAppliesAChannelRuleToThatChannelsToken()
    {
        var channelId = Guid.CreateVersion7();
        await AddRuleAsync(
            PricingStage.Channel, PriceRuleKind.Override, 15m, "Partner net rate", "USD", channelId);

        using var direct = CreateClient();
        (await QuoteAsync(direct, 1)).Lines.Single().Breakdown
            .ShouldNotContain(c => c.Label == "Partner net rate");

        using var partner = CreateClient(channelId);
        (await QuoteAsync(partner, 1)).Lines.Single().Breakdown
            .ShouldContain(c => c.Label == "Partner net rate");
    }

    [Fact]
    public async Task Quote_WithAPromoCodeRule_OnlyAppliesItWhenTheCodeIsSupplied()
    {
        await AddRuleAsync(
            PricingStage.PromoCode, PriceRuleKind.Percentage, -10m, "SAVE10", promoCode: "SAVE10");

        using var client = CreateClient();

        (await QuoteAsync(client, 1)).Lines.Single().Breakdown
            .ShouldNotContain(c => c.Label == "SAVE10", "the rule is inert without the code");

        var withCode = await client.PostAsJsonAsync(
            "/api/v1/quotes",
            new QuoteRequest([new QuoteLineRequest(_slotId, _adultId, 1)], PromoCode: "save10"),
            Token);

        var quote = await withCode.Content.ReadTicketingJsonAsync<QuoteResponse>(Token);

        quote!.Lines.Single().Breakdown.ShouldContain(c => c.Label == "SAVE10");
    }

    [Fact]
    public async Task Quote_WithAQuantityTierRule_AppliesItAcrossTheWholeBasket()
    {
        // "10% off at 5 or more" is a statement about the order, not about one line.
        await AddRuleAsync(
            PricingStage.QuantityTier, PriceRuleKind.Percentage, -10m, "Group rate", minimumQuantity: 5);

        using var client = CreateClient();

        (await QuoteAsync(client, 4)).Lines.Single().Breakdown
            .ShouldNotContain(c => c.Label == "Group rate");

        (await QuoteAsync(client, 5)).Lines.Single().Breakdown
            .ShouldContain(c => c.Label == "Group rate");
    }

    [Fact]
    public async Task Quote_HoldsNoInventory()
    {
        // A buyer browsing prices must not withhold units from everyone else.
        using var client = CreateClient();
        await QuoteAsync(client, quantity: 5);

        await using var context = _fixture.CreateContext(Tenant());
        var pool = await context.InventoryPools.AsNoTracking().SingleAsync(p => p.SlotId == _slotId, Token);

        pool.Held.ShouldBe(0);
        pool.Sold.ShouldBe(0);
    }

    [Fact]
    public async Task Quote_WithAnEmptyBasket_Returns422()
    {
        using var client = CreateClient();

        var response = await client.PostAsJsonAsync(
            "/api/v1/quotes", new QuoteRequest([]), Token);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);

        var problem = await response.Content.ReadTicketingJsonAsync<ProblemDocument>(Token);
        problem!.Code.ShouldBe("PRICING_BASKET_EMPTY");
    }

    [Fact]
    public async Task Quote_ForAnotherTenantsSlot_Returns404()
    {
        using var stranger = _factory.CreateClient();
        stranger.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: Guid.CreateVersion7(), roles: [Roles.BoxOffice]));

        var response = await stranger.PostAsJsonAsync(
            "/api/v1/quotes",
            new QuoteRequest([new QuoteLineRequest(_slotId, _adultId, 1)]),
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task PriceRules_CanBeCreatedListedUpdatedAndDeleted()
    {
        using var admin = CreateClient(role: Roles.ProductManager);

        var created = await admin.PostAsJsonAsync(
            $"/api/v1/products/{_productId}/price-rules",
            new CreatePriceRuleRequest("Peak", PricingStage.Date, PriceRuleKind.Percentage, 15m),
            Token);

        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        var rule = await created.Content.ReadTicketingJsonAsync<PriceRuleResponse>(Token);

        var listed = await admin.GetTicketingJsonAsync<List<PriceRuleResponse>>(
            $"/api/v1/products/{_productId}/price-rules", Token);
        listed!.ShouldContain(r => r.Id == rule!.Id);

        admin.DefaultRequestHeaders.IfMatch.ParseAdd(rule!.ETag);
        var updated = await admin.PutAsJsonAsync(
            $"/api/v1/products/{_productId}/price-rules/{rule.Id}",
            new UpdatePriceRuleRequest("Peak season", 20m, 1, false, true),
            Token);

        updated.StatusCode.ShouldBe(HttpStatusCode.OK);
        admin.DefaultRequestHeaders.IfMatch.Clear();

        var deleted = await admin.DeleteAsync(
            new Uri($"/api/v1/products/{_productId}/price-rules/{rule.Id}", UriKind.Relative), Token);

        deleted.StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task PriceRules_CannotBeCreatedOnTheBasePriceStage()
    {
        // Stage 1 is the ticket type's own price. A rule there would be a second, competing
        // source of truth for what a ticket costs.
        using var admin = CreateClient(role: Roles.ProductManager);

        var response = await admin.PostAsJsonAsync(
            $"/api/v1/products/{_productId}/price-rules",
            new CreatePriceRuleRequest("Nope", PricingStage.BasePrice, PriceRuleKind.Percentage, 10m),
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task PriceRules_RequireTheProductManagerRole()
    {
        using var boxOffice = CreateClient(role: Roles.BoxOffice);

        var response = await boxOffice.PostAsJsonAsync(
            $"/api/v1/products/{_productId}/price-rules",
            new CreatePriceRuleRequest("Sneaky", PricingStage.Date, PriceRuleKind.Percentage, -90m),
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task PriceRules_ChangesAreAudited()
    {
        using var admin = CreateClient(role: Roles.ProductManager);

        var created = await admin.PostAsJsonAsync(
            $"/api/v1/products/{_productId}/price-rules",
            new CreatePriceRuleRequest("Audited", PricingStage.Fees, PriceRuleKind.Percentage, 5m),
            Token);

        var rule = await created.Content.ReadTicketingJsonAsync<PriceRuleResponse>(Token);

        await using var context = _fixture.CreateContext(Tenant());
        var audit = await context.AuditEntries
            .AsNoTracking()
            .SingleAsync(a => a.EntityId == rule!.Id.ToString(), Token);

        audit.Action.ShouldBe("PriceRuleCreated");
        audit.EntityName.ShouldBe(nameof(PriceRule));
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private TestTenantContext Tenant() => new() { OrganizationId = _organizationId };

    private HttpClient CreateClient(Guid? channelId = null, string role = Roles.BoxOffice)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            TicketingApiFactory.CreateToken(
                organizationId: _organizationId,
                roles: [role],
                channelId: channelId));

        return client;
    }

    private async Task<QuoteResponse> QuoteAsync(HttpClient client, int quantity)
    {
        var response = await client.PostAsJsonAsync(
            "/api/v1/quotes",
            new QuoteRequest([new QuoteLineRequest(_slotId, _adultId, quantity)]),
            Token);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return (await response.Content.ReadTicketingJsonAsync<QuoteResponse>(Token))!;
    }

    private async Task ClearJurisdictionAsync()
    {
        await using var context = _fixture.CreateContext(Tenant());
        await context.Venues
            .Where(v => v.OrganizationId == _organizationId)
            .ExecuteUpdateAsync(set => set.SetProperty(v => v.TaxJurisdiction, (string?)null), Token);
    }

    private async Task AddRuleAsync(
        PricingStage stage,
        PriceRuleKind kind,
        decimal value,
        string label,
        string? currency = null,
        Guid? channelId = null,
        int? minimumQuantity = null,
        string? promoCode = null)
    {
        await using var context = _fixture.CreateContext(Tenant());

        var rule = PriceRule.Create(
            _organizationId, _productId, label, stage, kind, value, currency).Value;

        rule.Restrict(
            channelId: channelId,
            minimumQuantity: minimumQuantity,
            promoCode: promoCode);

        context.PriceRules.Add(rule);
        await context.SaveChangesAsync(Token);
    }

    private async Task SeedAsync()
    {
        await using var context = _fixture.CreateContext(Tenant());

        var venue = Venue.Create(_organizationId, "Taxed Venue", "America/New_York", 500).Value;
        venue.SetTaxJurisdiction("US-NY");

        var product = Product.Create(
            _organizationId, venue.Id, "Priced Product", ProductKind.Event, null, 100).Value;

        var start = DateTimeOffset.UtcNow.AddDays(30);
        var slot = Slot.Create(
            _organizationId, product.Id, start, start.AddHours(2), null, start).Value;

        var adult = TicketType.Create(
            _organizationId, product.Id, "ADULT", "Adult",
            Money.Of(25.00m, Currency.Usd), 1, 50).Value;

        var pool = Domain.Inventory.InventoryPool.Open(_organizationId, slot.Id, 100).Value;

        context.Venues.Add(venue);
        context.Products.Add(product);
        context.Slots.Add(slot);
        context.TicketTypes.Add(adult);
        context.InventoryPools.Add(pool);
        await context.SaveChangesAsync(Token);

        _productId = product.Id;
        _slotId = slot.Id;
        _adultId = adult.Id;
    }

    private sealed record ProblemDocument(string? Code, string? TraceId, int? Status);
}
