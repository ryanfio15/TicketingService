using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Ticketing.Application.Pricing;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Common;
using Ticketing.Domain.Pricing;
using Ticketing.Domain.Venues;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Pricing;

/// <summary>
/// Promo-code use limits (spec section 7): "a 100-use code can't be used 101 times."
/// </summary>
/// <remarks>
/// The same class of invariant as inventory, and tested the same way: the guarantee is the
/// conditional statement, so the test that matters is the concurrent one. A read-then-write would
/// pass every sequential test here and fail the moment a campaign got popular.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class PromoCodeLimitTests : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private readonly TicketingApiFactory _factory;
    private readonly TestTenantContext _tenant = new() { OrganizationId = Guid.CreateVersion7() };

    private Guid _productId;

    public PromoCodeLimitTests(DatabaseFixture fixture)
    {
        _fixture = fixture;
        _factory = new TicketingApiFactory { TenantOverride = _tenant };
        _factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] = fixture.ConnectionString;
    }

    public async ValueTask InitializeAsync()
    {
        _factory.StartHost();
        await SeedAsync();
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Consume_UpToTheLimit_Succeeds()
    {
        var rule = await AddCodeAsync("SAVE10", totalUseLimit: 3);

        for (var i = 0; i < 3; i++)
        {
            var taken = await Store().TryConsumeAsync(
                rule, Guid.CreateVersion7(), "SAVE10", null, DateTimeOffset.UtcNow, Token);

            taken.ShouldBeTrue($"use {i + 1} of 3 must be allowed");
        }

        (await TotalUsesOf(rule)).ShouldBe(3);
    }

    [Fact]
    public async Task Consume_PastTheLimit_IsRefused()
    {
        var rule = await AddCodeAsync("SAVE10", totalUseLimit: 2);

        await ConsumeAsync(rule, "SAVE10");
        await ConsumeAsync(rule, "SAVE10");

        var third = await Store().TryConsumeAsync(
            rule, Guid.CreateVersion7(), "SAVE10", null, DateTimeOffset.UtcNow, Token);

        third.ShouldBeFalse();
        (await TotalUsesOf(rule)).ShouldBe(2, "a refused use must not increment the counter");
    }

    [Fact]
    public async Task Consume_With200ConcurrentOrdersOnA100UseCode_Grants100()
    {
        // Spec section 7's guarantee, under the traffic that actually breaks a read-then-write.
        var rule = await AddCodeAsync("FLASH", totalUseLimit: 100);

        var attempts = Enumerable
            .Range(0, 200)
            .Select(_ => Task.Run(
                async () => await Store().TryConsumeAsync(
                    rule, Guid.CreateVersion7(), "FLASH", null, DateTimeOffset.UtcNow, Token),
                Token))
            .ToList();

        var results = await Task.WhenAll(attempts);

        results.Count(taken => taken).ShouldBe(100, "a 100-use code cannot be used 101 times");
        (await TotalUsesOf(rule)).ShouldBe(100);

        await using var context = _fixture.CreateContext(_tenant);
        var redemptions = await context.PromoCodeRedemptions
            .CountAsync(r => r.PriceRuleId == rule, Token);

        redemptions.ShouldBe(100, "the counter and the redemption rows must agree");
    }

    [Fact]
    public async Task Consume_TwiceForTheSameOrder_TakesOneUse()
    {
        // A retried checkout. The redemption row is unique per order, so the repeat is recognised
        // rather than counted again.
        var rule = await AddCodeAsync("RETRY", totalUseLimit: 5);
        var orderId = Guid.CreateVersion7();

        var first = await Store().TryConsumeAsync(
            rule, orderId, "RETRY", null, DateTimeOffset.UtcNow, Token);
        var second = await Store().TryConsumeAsync(
            rule, orderId, "RETRY", null, DateTimeOffset.UtcNow, Token);

        first.ShouldBeTrue();
        second.ShouldBeTrue("a retry reports success rather than refusing the buyer");

        (await TotalUsesOf(rule)).ShouldBe(1, "but it must only cost the campaign one use");
    }

    [Fact]
    public async Task Consume_BeyondOneCustomersLimit_IsRefusedWhileOthersStillSucceed()
    {
        var rule = await AddCodeAsync("ONEEACH", totalUseLimit: 100, perCustomerLimit: 1);

        (await ConsumeAsync(rule, "ONEEACH", "buyer-a")).ShouldBeTrue();
        (await ConsumeAsync(rule, "ONEEACH", "buyer-a")).ShouldBeFalse("one each means one each");
        (await ConsumeAsync(rule, "ONEEACH", "buyer-b")).ShouldBeTrue("another buyer is unaffected");

        (await TotalUsesOf(rule)).ShouldBe(2);
    }

    [Fact]
    public async Task Consume_WithConcurrentOrdersFromOneCustomer_HonoursThePerCustomerLimit()
    {
        // Two tabs, one buyer. The count is taken under a lock inside the transaction, or both
        // would see it below the limit.
        var rule = await AddCodeAsync("ONEEACH", totalUseLimit: 100, perCustomerLimit: 1);

        var attempts = Enumerable
            .Range(0, 10)
            .Select(_ => Task.Run(
                async () => await Store().TryConsumeAsync(
                    rule, Guid.CreateVersion7(), "ONEEACH", "buyer-a", DateTimeOffset.UtcNow, Token),
                Token))
            .ToList();

        var results = await Task.WhenAll(attempts);

        results.Count(taken => taken).ShouldBe(1);
    }

    [Fact]
    public async Task Return_GivesTheUseBackToTheCampaign()
    {
        // A void returns the use; a refund does not (maintainer's decision, 2026-12-19).
        var rule = await AddCodeAsync("VOIDME", totalUseLimit: 1);
        var orderId = Guid.CreateVersion7();

        await Store().TryConsumeAsync(rule, orderId, "VOIDME", null, DateTimeOffset.UtcNow, Token);
        (await TotalUsesOf(rule)).ShouldBe(1);

        // Exhausted while the order stands.
        (await ConsumeAsync(rule, "VOIDME")).ShouldBeFalse();

        var returned = await Store().ReturnForOrderAsync(orderId, _tenant.OrganizationId, DateTimeOffset.UtcNow, Token);
        returned.ShouldBe(1);

        (await TotalUsesOf(rule)).ShouldBe(0, "the campaign gets its use back");
        (await ConsumeAsync(rule, "VOIDME")).ShouldBeTrue("so somebody else can use it");
    }

    [Fact]
    public async Task Return_AppliedTwice_GivesTheUseBackOnlyOnce()
    {
        // A void applied twice must not hand a campaign more uses than it ever had.
        var rule = await AddCodeAsync("VOIDME", totalUseLimit: 5);
        var orderId = Guid.CreateVersion7();

        await Store().TryConsumeAsync(rule, orderId, "VOIDME", null, DateTimeOffset.UtcNow, Token);

        (await Store().ReturnForOrderAsync(orderId, _tenant.OrganizationId, DateTimeOffset.UtcNow, Token)).ShouldBe(1);
        (await Store().ReturnForOrderAsync(orderId, _tenant.OrganizationId, DateTimeOffset.UtcNow, Token)).ShouldBe(0);

        (await TotalUsesOf(rule)).ShouldBe(0);
    }

    [Fact]
    public async Task Consume_ForAnotherTenantsRule_IsRefused()
    {
        var rule = await AddCodeAsync("SAVE10", totalUseLimit: 5);
        var owner = _tenant.OrganizationId;

        _tenant.OrganizationId = Guid.CreateVersion7();
        (await ConsumeAsync(rule, "SAVE10")).ShouldBeFalse();

        _tenant.OrganizationId = owner;
        (await TotalUsesOf(rule)).ShouldBe(0);
    }

    [Fact]
    public async Task Restrict_WithAUseLimitButNoCode_IsRefused()
    {
        // A limit on an unconditional rule would silently cap how many orders the rule applies to
        // at all, which nobody configuring a discount intends.
        var rule = PriceRule.Create(
            _tenant.OrganizationId, _productId, "No code",
            PricingStage.Fees, PriceRuleKind.Percentage, 5m, null).Value;

        var restricted = rule.Restrict(totalUseLimit: 10);

        restricted.IsFailure.ShouldBeTrue();
        restricted.Error.ShouldBe(PricingErrors.RuleInvalid);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private IPromoCodeStore Store() =>
        _factory.Services.CreateScope().ServiceProvider.GetRequiredService<IPromoCodeStore>();

    private Task<bool> ConsumeAsync(Guid ruleId, string code, string? customer = null) =>
        Store().TryConsumeAsync(
            ruleId, Guid.CreateVersion7(), code, customer, DateTimeOffset.UtcNow, Token);

    private async Task<int> TotalUsesOf(Guid ruleId)
    {
        await using var context = _fixture.CreateContext(_tenant);

        return (await context.PriceRules.AsNoTracking()
            .SingleAsync(r => r.Id == ruleId, Token)).TotalUses;
    }

    private async Task<Guid> AddCodeAsync(
        string code,
        int? totalUseLimit = null,
        int? perCustomerLimit = null)
    {
        await using var context = _fixture.CreateContext(_tenant);

        var rule = PriceRule.Create(
            _tenant.OrganizationId,
            _productId,
            code,
            PricingStage.PromoCode,
            PriceRuleKind.Percentage,
            -10m,
            null).Value;

        rule.Restrict(
            promoCode: code,
            totalUseLimit: totalUseLimit,
            perCustomerLimit: perCustomerLimit).IsSuccess.ShouldBeTrue();

        context.PriceRules.Add(rule);
        await context.SaveChangesAsync(Token);

        return rule.Id;
    }

    private async Task SeedAsync()
    {
        await using var context = _fixture.CreateContext(_tenant);

        var venue = Venue.Create(_tenant.OrganizationId, "Promo Venue", "UTC", 100).Value;
        var product = Product.Create(
            _tenant.OrganizationId, venue.Id, "Promo Product", ProductKind.Event, null, 50).Value;

        context.Venues.Add(venue);
        context.Products.Add(product);
        await context.SaveChangesAsync(Token);

        _productId = product.Id;
    }
}
