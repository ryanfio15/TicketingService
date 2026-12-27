using Shouldly;
using Ticketing.Domain.Catalog;
using Ticketing.Domain.Common;
using Ticketing.Domain.Orders;

namespace Ticketing.UnitTests.Orders;

/// <summary>Refund recording and the per-product policy (docs/design/phase1.md section 11).</summary>
[Trait("Category", "Unit")]
public sealed class RefundTests
{
    private static readonly Guid Org = Guid.CreateVersion7();
    private static readonly Guid OrderId = Guid.CreateVersion7();
    private static readonly DateTimeOffset Now = new(2027, 6, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Record_StartsPending()
    {
        // Pending, not Succeeded: the row exists before the provider is called, which is what
        // makes a crash between the two steps recoverable.
        var refund = Record().Value;

        refund.Status.ShouldBe(RefundStatus.Pending);
        refund.SettledAt.ShouldBeNull();
        refund.FailureReason.ShouldBeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Record_ReturningNothing_Fails(decimal amount)
    {
        // Usually means a fee swallowed the whole line. The caller should hear that rather than
        // get a refund that moves no money.
        var refund = Record(amount: amount);

        refund.IsFailure.ShouldBeTrue();
        refund.Error.Code.ShouldBe(RefundErrors.AmountInvalid.Code);
    }

    [Fact]
    public void Record_WithoutAReason_Fails()
    {
        var refund = Record(reason: "  ");

        refund.IsFailure.ShouldBeTrue();
        refund.Error.Code.ShouldBe(RefundErrors.ReasonRequired.Code);
    }

    [Fact]
    public void Succeed_Twice_IsIdempotent()
    {
        // Step three can run twice after a retry.
        var refund = Record().Value;

        refund.Succeed(Now).IsSuccess.ShouldBeTrue();
        refund.Succeed(Now.AddMinutes(1)).IsSuccess.ShouldBeTrue();

        refund.Status.ShouldBe(RefundStatus.Succeeded);
        refund.SettledAt.ShouldBe(Now, "the first settlement is the one that happened");
    }

    [Fact]
    public void Fail_AfterSucceeding_IsRefused()
    {
        // Money that has gone back cannot un-go back. A late failure report is a provider bug,
        // and recording it would misstate the ledger.
        var refund = Record().Value;
        refund.Succeed(Now);

        var failed = refund.Fail("card_expired");

        failed.IsFailure.ShouldBeTrue();
        failed.Error.Code.ShouldBe(RefundErrors.InvalidState.Code);
        refund.Status.ShouldBe(RefundStatus.Succeeded);
    }

    [Fact]
    public void Include_TheSameTicketTwice_AddsItOnce()
    {
        var refund = Record().Value;
        var ticketId = Guid.CreateVersion7();

        refund.Include(ticketId);
        refund.Include(ticketId);

        refund.Tickets.Count.ShouldBe(1);
    }

    [Fact]
    public void IsRefundableAt_WithNoCutoff_IsAlwaysTrue()
    {
        // Null means "no cutoff", which is deliberately distinct from a cutoff of zero.
        var product = Product();

        product.IsRefundableAt(Now, Now.AddYears(1)).ShouldBeTrue();
    }

    [Fact]
    public void IsRefundableAt_RespectsTheCutoff()
    {
        var product = Product();
        product.SetRefundPolicy(cutoffHours: 24, fee: 0m).IsSuccess.ShouldBeTrue();

        var startsAt = Now.AddHours(48);

        product.IsRefundableAt(startsAt, Now).ShouldBeTrue("48 hours out is inside a 24-hour cutoff");
        product.IsRefundableAt(startsAt, startsAt.AddHours(-24)).ShouldBeTrue("the boundary is inclusive");
        product.IsRefundableAt(startsAt, startsAt.AddHours(-23)).ShouldBeFalse("past the cutoff");
    }

    [Fact]
    public void SetRefundPolicy_WithACutoffOfZero_MeansUntilItStarts()
    {
        // The case a null-as-zero shortcut would get wrong.
        var product = Product();
        product.SetRefundPolicy(cutoffHours: 0, fee: 0m).IsSuccess.ShouldBeTrue();

        var startsAt = Now.AddHours(5);

        product.IsRefundableAt(startsAt, startsAt.AddMinutes(-1)).ShouldBeTrue();
        product.IsRefundableAt(startsAt, startsAt.AddMinutes(1)).ShouldBeFalse();
    }

    [Fact]
    public void DrawFrom_MoreThanTheRefundOrTheSamePaymentTwice_Fails()
    {
        var refund = Record(amount: 25.00m).Value;
        var payment = Guid.CreateVersion7();

        refund.DrawFrom(payment, 20.00m).IsSuccess.ShouldBeTrue();

        refund.DrawFrom(payment, 1.00m).IsFailure.ShouldBeTrue();
        refund.DrawFrom(Guid.CreateVersion7(), 5.01m).IsFailure.ShouldBeTrue();
        refund.DrawFrom(Guid.CreateVersion7(), 0m).IsFailure.ShouldBeTrue();
        refund.DrawFrom(Guid.CreateVersion7(), 5.00m).IsSuccess.ShouldBeTrue();
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, -5)]
    public void SetRefundPolicy_WithNegativeValues_Fails(int cutoffHours, decimal fee)
    {
        var product = Product();

        var result = product.SetRefundPolicy(cutoffHours, fee);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe(ProductErrors.RefundPolicyInvalid.Code);
    }

    private static Product Product() =>
        Ticketing.Domain.Catalog.Product.Create(
            Org, Guid.CreateVersion7(), "Refundable Show", ProductKind.Event, null, 100).Value;

    private static Result<Refund> Record(
        decimal amount = 25.00m,
        decimal fee = 0m,
        string? reason = "buyer changed their mind") =>
        Refund.Record(Org, OrderId, reason, amount, fee, "USD", "support@example.test", Now);
}
