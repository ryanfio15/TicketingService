using Shouldly;
using Ticketing.Domain.Common;
using Ticketing.Domain.Pricing;

namespace Ticketing.UnitTests.Pricing;

/// <summary>
/// The pricing pipeline (spec section 7). Pure and deterministic, so these are unit tests with no
/// I/O and no mocks of the domain.
/// </summary>
/// <remarks>
/// Pricing is where a bug costs money directly and silently: nothing fails, the buyer is simply
/// charged the wrong amount. The spec asks for exhaustive unit coverage for exactly that reason.
/// </remarks>
[Trait("Category", "Unit")]
public sealed class PricingEngineTests
{
    private static readonly Guid Org = Guid.CreateVersion7();
    private static readonly Guid ProductId = Guid.CreateVersion7();
    private static readonly Guid SlotId = Guid.CreateVersion7();
    private static readonly Guid AdultId = Guid.CreateVersion7();
    private static readonly Guid ChildId = Guid.CreateVersion7();
    private static readonly DateTimeOffset Now = new(2027, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset SlotStart = new(2027, 7, 1, 19, 30, 0, TimeSpan.Zero);

    private readonly PricingEngine _engine = new();

    [Fact]
    public void Calculate_WithNoRules_ChargesTheBasePrice()
    {
        var quote = Price(Context(Entry(AdultId, 2, 25.00m)));

        quote.Lines.Single().UnitPrice.Amount.ShouldBe(25.00m);
        quote.Total.Amount.ShouldBe(50.00m);
    }

    [Fact]
    public void Calculate_WithAnEmptyBasket_ReturnsBasketEmpty()
    {
        var result = _engine.Calculate(Context(), []);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(PricingErrors.BasketEmpty);
    }

    [Fact]
    public void Calculate_RunsStagesInOrderSoFeesApplyAfterDiscounts()
    {
        // The ordering that makes stage numbers matter. A 20% discount then a 10% fee on 100 gives
        // 80 + 8 = 88. Reversed it would be 110 - 22 = 88 as well, so the test uses figures where
        // the two differ: the fee is a percentage of the *discounted* price.
        var rules = new[]
        {
            Percentage(PricingStage.Date, -20m, "Early bird"),
            Percentage(PricingStage.Fees, 10m, "Service fee"),
        };

        var quote = Price(Context(Entry(AdultId, 1, 100.00m)), rules);
        var line = quote.Lines.Single();

        line.Components[1].Amount.Amount.ShouldBe(-20.00m);
        line.Components[2].Amount.Amount.ShouldBe(8.00m, "the fee is 10% of 80, not of 100");
        line.UnitPrice.Amount.ShouldBe(88.00m);
    }

    [Fact]
    public void Calculate_WithinAStage_RunsRulesByPriority()
    {
        var rules = new[]
        {
            Percentage(PricingStage.Fees, 10m, "Second", priority: 2, stackable: true),
            Percentage(PricingStage.Fees, 10m, "First", priority: 1, stackable: true),
        };

        var line = Price(Context(Entry(AdultId, 1, 100.00m)), rules).Lines.Single();

        line.Components[1].Label.ShouldBe("First");
        line.Components[2].Label.ShouldBe("Second");
    }

    [Fact]
    public void Calculate_WithANonStackableRule_StopsLaterRulesInThatStageOnly()
    {
        // Non-stackable stops the rest of its own stage, not the pipeline. A fee must still apply
        // after a non-stackable discount, or every discounted basket would lose its service fee.
        var rules = new[]
        {
            Percentage(PricingStage.Date, -20m, "Best discount", priority: 1, stackable: false),
            Percentage(PricingStage.Date, -10m, "Also a discount", priority: 2, stackable: true),
            Percentage(PricingStage.Fees, 10m, "Service fee"),
        };

        var line = Price(Context(Entry(AdultId, 1, 100.00m)), rules).Lines.Single();

        line.Components.Count.ShouldBe(3, "the second date rule must not run");
        line.Components.ShouldNotContain(c => c.Label == "Also a discount");
        line.Components[2].Label.ShouldBe("Service fee");
        line.UnitPrice.Amount.ShouldBe(88.00m);
    }

    [Fact]
    public void Calculate_WithStackableRules_AppliesThemAll()
    {
        var rules = new[]
        {
            Percentage(PricingStage.Fees, 10m, "Booking fee", priority: 1, stackable: true),
            Fixed(PricingStage.Fees, 2.50m, "Per-ticket fee", priority: 2, stackable: true),
        };

        var line = Price(Context(Entry(AdultId, 1, 100.00m)), rules).Lines.Single();

        line.UnitPrice.Amount.ShouldBe(112.50m);
    }

    [Fact]
    public void Calculate_RoundsAtEveryStepToTheCurrencysMinorUnit()
    {
        // 33.33% of 10.00 is 3.333. Rounded away from zero at each step, the component is 3.33.
        // Without per-step rounding the fraction would survive into the total and the order would
        // not reconcile to the cent.
        var line = Price(
            Context(Entry(AdultId, 3, 10.00m)),
            [Percentage(PricingStage.Fees, 33.33m, "Odd fee")]).Lines.Single();

        line.Components[1].Amount.Amount.ShouldBe(3.33m);
        line.UnitPrice.Amount.ShouldBe(13.33m);
        line.Total.Amount.ShouldBe(39.99m, "rounded per unit, then multiplied");
    }

    [Fact]
    public void Calculate_RoundsHalfAwayFromZero()
    {
        // 5% of 10.05 is 0.5025 -> 0.50; 5% of 10.10 is 0.505 -> 0.51, not 0.50 as banker's
        // rounding would give. Spec section 7 specifies MidpointRounding.AwayFromZero.
        var line = Price(
            Context(Entry(AdultId, 1, 10.10m)),
            [Percentage(PricingStage.Fees, 5m, "Fee")]).Lines.Single();

        line.Components[1].Amount.Amount.ShouldBe(0.51m);
    }

    [Fact]
    public void Calculate_InAZeroDecimalCurrency_RoundsToWholeUnits()
    {
        // JPY has no minor unit. A rule yielding fractions must not produce a price no one can pay.
        var yen = Currency.FromCode("JPY").Value;
        var context = new PricingContext(
            [new BasketEntry(SlotId, AdultId, 1, Money.Of(1000m, yen), SlotStart)],
            yen,
            Now);

        var result = _engine.Calculate(context, [Percentage(PricingStage.Fees, 3.5m, "Fee")]);

        result.Value.Lines.Single().Components[1].Amount.Amount.ShouldBe(35m);
        result.Value.Total.Amount.ShouldBe(1035m);
    }

    [Fact]
    public void Calculate_TotalIsTheSumOfTheRoundedLines()
    {
        // The reconciliation guarantee: the order total must equal the sum of the figures the
        // buyer was shown, not a recomputation from unrounded intermediates.
        var quote = Price(
            Context(Entry(AdultId, 3, 10.00m), Entry(ChildId, 2, 7.77m)),
            [Percentage(PricingStage.Fees, 33.33m, "Odd fee")]);

        var sum = quote.Lines.Sum(l => l.Total.Amount);

        quote.Total.Amount.ShouldBe(sum);
    }

    [Fact]
    public void Calculate_WithAnOverride_ReplacesTheRunningPrice()
    {
        var rules = new[] { Override(PricingStage.Channel, 15.00m, "Partner net rate") };

        var line = Price(Context(Entry(AdultId, 1, 25.00m)), rules).Lines.Single();

        line.UnitPrice.Amount.ShouldBe(15.00m);
        line.Components[1].Amount.Amount.ShouldBe(-10.00m, "the component shows the delta applied");
    }

    [Fact]
    public void Calculate_WhenRulesReduceALineBelowZero_ReturnsNegativeTotal()
    {
        // Discounting to zero is legitimate -- a complimentary ticket. Below zero would pay the
        // buyer to attend, which is always a misconfiguration.
        var rules = new[]
        {
            Fixed(PricingStage.PromoCode, -30.00m, "Over-generous code"),
        };

        var result = _engine.Calculate(Context(Entry(AdultId, 1, 25.00m)), rules);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(PricingErrors.NegativeTotal);
    }

    [Fact]
    public void Calculate_DiscountingExactlyToZero_IsAllowed()
    {
        var rules = new[] { Percentage(PricingStage.PromoCode, -100m, "Comp") };

        var quote = Price(Context(Entry(AdultId, 2, 25.00m)), rules);

        quote.Total.Amount.ShouldBe(0m);
    }

    [Fact]
    public void Calculate_WithMixedCurrencies_ReturnsCurrencyMismatch()
    {
        var context = new PricingContext(
            [
                new BasketEntry(SlotId, AdultId, 1, Money.Of(25m, Currency.Usd), SlotStart),
                new BasketEntry(SlotId, ChildId, 1, Money.Of(25m, Currency.FromCode("EUR").Value), SlotStart),
            ],
            Currency.Usd,
            Now);

        var result = _engine.Calculate(context, []);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(PricingErrors.CurrencyMismatch);
    }

    [Fact]
    public void Calculate_IsDeterministic()
    {
        // The property the whole design rests on: checkout re-prices and compares, and a refund
        // re-derives a years-old breakdown. Both need the same input to give the same answer.
        var rules = new[]
        {
            Percentage(PricingStage.Date, -15m, "Early bird"),
            Percentage(PricingStage.Fees, 7.5m, "Service fee"),
        };

        var first = Price(Context(Entry(AdultId, 3, 19.99m)), rules);
        var second = Price(Context(Entry(AdultId, 3, 19.99m)), rules);

        second.Total.ShouldBe(first.Total);
        second.Lines.Single().Components
            .Select(c => c.Amount.Amount)
            .ShouldBe(first.Lines.Single().Components.Select(c => c.Amount.Amount));
    }

    private static BasketEntry Entry(Guid ticketTypeId, int quantity, decimal basePrice) =>
        new(SlotId, ticketTypeId, quantity, Money.Of(basePrice, Currency.Usd), SlotStart);

    private static PricingContext Context(params BasketEntry[] entries) =>
        new(entries, Currency.Usd, Now);

    private PriceQuote Price(PricingContext context, IReadOnlyList<IPriceRule>? rules = null)
    {
        var result = _engine.Calculate(context, rules ?? []);
        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Error.Code : "priced");

        return result.Value;
    }

    private static IPriceRule Percentage(
        PricingStage stage,
        decimal percentage,
        string label,
        int priority = 0,
        bool stackable = false) =>
        Rule(stage, PriceRuleKind.Percentage, percentage, null, label, priority, stackable);

    private static IPriceRule Fixed(
        PricingStage stage,
        decimal amount,
        string label,
        int priority = 0,
        bool stackable = false) =>
        Rule(stage, PriceRuleKind.FixedAmount, amount, "USD", label, priority, stackable);

    private static IPriceRule Override(PricingStage stage, decimal amount, string label) =>
        Rule(stage, PriceRuleKind.Override, amount, "USD", label, 0, false);

    private static IPriceRule Rule(
        PricingStage stage,
        PriceRuleKind kind,
        decimal value,
        string? currency,
        string label,
        int priority,
        bool stackable) =>
        PriceRule.Create(Org, ProductId, label, stage, kind, value, currency, priority, stackable)
            .Value
            .ToPriceRule();
}
