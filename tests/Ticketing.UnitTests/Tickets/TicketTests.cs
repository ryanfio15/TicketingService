using Shouldly;
using Ticketing.Domain.Tickets;

namespace Ticketing.UnitTests.Tickets;

/// <summary>
/// Ticket issuance rules and the after-sale transitions (docs/design/phase1.md sections 10
/// and 11).
/// </summary>
/// <remarks>
/// Redemption itself is not covered here. Invariant 2 makes it a property of one guarded UPDATE,
/// so it is proven in <c>RedemptionConcurrencyTests</c> against real SQL, not in memory.
/// </remarks>
[Trait("Category", "Unit")]
public sealed class TicketTests
{
    private static readonly Guid Org = Guid.CreateVersion7();
    private static readonly Guid OrderId = Guid.CreateVersion7();
    private static readonly Guid LineId = Guid.CreateVersion7();
    private static readonly Guid SlotId = Guid.CreateVersion7();
    private static readonly Guid TypeId = Guid.CreateVersion7();
    private static readonly DateTimeOffset Now = new(2027, 6, 1, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Issue_WithValidInput_StartsIssuedAtVersionOne()
    {
        var result = Issue();

        result.IsSuccess.ShouldBeTrue();

        var ticket = result.Value;
        ticket.Status.ShouldBe(TicketStatus.Issued);
        ticket.Version.ShouldBe(1);
        ticket.RedemptionCount.ShouldBe(0);
        ticket.MaxRedemptions.ShouldBe(1);
        ticket.ExchangedFromTicketId.ShouldBeNull();
        ticket.Code.Length.ShouldBe(TicketCode.Length);
    }

    [Fact]
    public void Issue_GivesEveryTicketItsOwnCode()
    {
        // Four adults on one line are four tickets, each independently redeemable, so they must
        // not share a code -- one scan would otherwise admit the whole party.
        var codes = Enumerable.Range(0, 4).Select(_ => Issue().Value.Code).ToList();

        codes.Distinct(StringComparer.Ordinal).Count().ShouldBe(4);
    }

    [Fact]
    public void Issue_WithAWindowThatClosesWhenItOpens_Fails()
    {
        var result = Issue(validTo: Now);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe(TicketErrors.ValidityWindowInvalid.Code);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Issue_WithoutAtLeastOneRedemption_Fails(int maxRedemptions)
    {
        var result = Issue(maxRedemptions: maxRedemptions);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe(TicketErrors.MaxRedemptionsInvalid.Code);
    }

    [Fact]
    public void Void_WithoutAReason_IsRefused()
    {
        // Spec section 11 requires a reason code on every void, because the audit entry is the
        // only record of why an admission someone paid for stopped working.
        var ticket = Issue().Value;

        var result = ticket.Void(" ", Now);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe(TicketErrors.VoidReasonRequired.Code);
        ticket.Status.ShouldBe(TicketStatus.Issued);
    }

    [Fact]
    public void Void_Twice_IsIdempotent()
    {
        var ticket = Issue().Value;

        ticket.Void("issued in error", Now).IsSuccess.ShouldBeTrue();
        ticket.Void("issued in error", Now).IsSuccess.ShouldBeTrue();

        ticket.Status.ShouldBe(TicketStatus.Voided);
    }

    [Fact]
    public void Void_AfterRefund_IsRefused()
    {
        var ticket = Issue().Value;
        ticket.MarkRefunded(Now);

        var result = ticket.Void("changed my mind", Now);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe(TicketErrors.NotVoidable.Code);
        ticket.Status.ShouldBe(TicketStatus.Refunded);
    }

    [Fact]
    public void MarkRefunded_Twice_IsIdempotent()
    {
        // A refund commits in one transaction, then calls the gateway, then records the result.
        // A retry after a crash between those steps must not fail on work already done.
        var ticket = Issue().Value;

        ticket.MarkRefunded(Now).IsSuccess.ShouldBeTrue();
        ticket.MarkRefunded(Now).IsSuccess.ShouldBeTrue();

        ticket.Status.ShouldBe(TicketStatus.Refunded);
    }

    [Fact]
    public void MarkExchanged_OnAVoidedTicket_IsRefused()
    {
        var ticket = Issue().Value;
        ticket.Void("fraud", Now);

        var result = ticket.MarkExchanged(Now);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe(TicketErrors.NotExchangeable.Code);
    }

    [Fact]
    public void Reissue_IncrementsTheVersionAndKeepsTheCode()
    {
        // Spec section 10: a reissue retires the barcode in circulation by moving the version on.
        // The code is unchanged, so anything holding the code still resolves the same ticket --
        // only the signed payload, which carries the version, stops verifying.
        var ticket = Issue().Value;
        var code = ticket.Code;

        ticket.Reissue(Now).IsSuccess.ShouldBeTrue();

        ticket.Version.ShouldBe(2);
        ticket.Code.ShouldBe(code);
        ticket.Status.ShouldBe(TicketStatus.Issued);
    }

    [Fact]
    public void Reissue_OfAVoidedTicket_IsRefused()
    {
        var ticket = Issue().Value;
        ticket.Void("complimentary withdrawn", Now);

        var result = ticket.Reissue(Now);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe(TicketErrors.NotReissuable.Code);
    }

    [Fact]
    public void Issue_FromAnExchange_RecordsWhatItReplaced()
    {
        var original = Issue().Value;

        var replacement = Issue(exchangedFrom: original.Id).Value;

        replacement.ExchangedFromTicketId.ShouldBe(original.Id);
    }

    private static Ticketing.Domain.Common.Result<Ticket> Issue(
        DateTimeOffset? validTo = null,
        int maxRedemptions = Ticket.DefaultMaxRedemptions,
        Guid? exchangedFrom = null) =>
        Ticket.Issue(
            Org,
            OrderId,
            LineId,
            SlotId,
            TypeId,
            validFrom: Now,
            validTo: validTo ?? Now.AddHours(3),
            issuedAt: Now,
            maxRedemptions: maxRedemptions,
            exchangedFromTicketId: exchangedFrom);
}
