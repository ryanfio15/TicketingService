using Shouldly;
using Ticketing.Domain.Channels;

namespace Ticketing.UnitTests.Channels;

/// <summary>
/// Channel configuration rules (spec section 8). Test-first territory: these decide what a
/// reseller may sell and under whose payment terms, so a rule that fails open sells somebody
/// else's inventory.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ChannelTests
{
    private static readonly Guid Org = Guid.CreateVersion7();
    private static readonly Guid ProductId = Guid.CreateVersion7();
    private static readonly DateTimeOffset SlotStart =
        new(2027, 6, 1, 19, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Create_WithValidInput_StartsSuspended()
    {
        var channel = CreateChannel();

        channel.IsSuccess.ShouldBeTrue();

        // A channel must never be born selling. Spec section 12.6 makes activation the last step
        // of onboarding, after credentials and a webhook exist; a channel that sells on creation
        // cannot have that order enforced.
        channel.Value.Status.ShouldBe(ChannelStatus.Suspended);
    }

    [Fact]
    public void Create_UpperCasesTheCode()
    {
        var channel = CreateChannel(code: " web-store ");

        // The code identifies the channel in statements and reports. Two channels differing only
        // in case would make a statement ambiguous, and the unique index would not catch it.
        channel.Value.Code.ShouldBe("WEB-STORE");
    }

    [Fact]
    public void Create_WithBlankCode_ReturnsCodeRequired()
    {
        var result = CreateChannel(code: "   ");

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(ChannelErrors.CodeRequired);
    }

    [Fact]
    public void Create_WithUndefinedType_ReturnsTypeInvalid()
    {
        // Guards against a client sending an out-of-range integer for the enum.
        var result = CreateChannel(type: (ChannelType)99);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(ChannelErrors.TypeInvalid);
    }

    [Fact]
    public void Create_OnAccountWithoutPartnerType_ReturnsOnAccountRequiresPartner()
    {
        // OnAccount means somebody else took the money and owes it to us. A first-party channel
        // on account would describe the organization owing itself, and the partner statement
        // would have nobody to address.
        var result = CreateChannel(
            type: ChannelType.Web,
            paymentMode: ChannelPaymentMode.OnAccount);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(ChannelErrors.OnAccountRequiresPartner);
    }

    [Fact]
    public void Create_OnAccountForPartner_Succeeds()
    {
        var result = CreateChannel(
            type: ChannelType.Partner,
            paymentMode: ChannelPaymentMode.OnAccount);

        result.IsSuccess.ShouldBeTrue();
        result.Value.PaymentMode.ShouldBe(ChannelPaymentMode.OnAccount);
    }

    [Fact]
    public void Create_WithSalesWindowOffsetBeyondCeiling_ReturnsOffsetInvalid()
    {
        // An unbounded offset silently closes the channel: an offset longer than the booking
        // horizon means no slot is ever sellable, which looks identical to a suspension nobody
        // ordered.
        var result = CreateChannel(
            salesWindowOffsetMinutes: Channel.MaxSalesWindowOffsetMinutes + 1);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(ChannelErrors.SalesWindowOffsetInvalid);
    }

    [Fact]
    public void Create_WithHoldOverrideBeyondProductCeiling_ReturnsHoldMinutesInvalid()
    {
        // A hold is inventory withheld from everyone else. A channel must not be able to opt out
        // of the ceiling the product obeys.
        var result = CreateChannel(holdMinutesOverride: 61);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(ChannelErrors.HoldMinutesInvalid);
    }

    [Fact]
    public void Create_WithZeroMaxTicketsPerOrder_ReturnsMaxTicketsInvalid()
    {
        // Zero would be a channel that may sell nothing, which is what suspension is for.
        var result = CreateChannel(maxTicketsPerOrder: 0);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(ChannelErrors.MaxTicketsPerOrderInvalid);
    }

    [Fact]
    public void Update_CannotChangeTypeOrCode()
    {
        var channel = CreateChannel(code: "WEB", type: ChannelType.Web).Value;

        var result = channel.Update(
            "Renamed",
            ChannelPaymentMode.Collected,
            salesWindowOffsetMinutes: 60,
            maxTicketsPerOrder: null,
            holdMinutesOverride: null,
            rateLimitTier: null);

        result.IsSuccess.ShouldBeTrue();
        channel.Name.ShouldBe("Renamed");

        // Both appear in orders already placed and reports already run, so changing either would
        // retitle history rather than describe a new arrangement.
        channel.Code.ShouldBe("WEB");
        channel.Type.ShouldBe(ChannelType.Web);
    }

    [Fact]
    public void MaySell_UnderAllProducts_AllowsAnything()
    {
        var channel = CreateChannel(catalogMode: ChannelCatalogMode.AllProducts).Value;

        channel.MaySell(ProductId).ShouldBeTrue();
        channel.MaySell(Guid.CreateVersion7()).ShouldBeTrue();
    }

    [Fact]
    public void MaySell_UnderListedOnlyWithEmptyCatalog_AllowsNothing()
    {
        var channel = CreateChannel(catalogMode: ChannelCatalogMode.ListedOnly).Value;

        // Fails closed. A listed-only channel nobody has configured sells nothing, which is loud;
        // the alternative reading -- "no list means no restriction" -- would hand a new partner
        // the whole catalogue.
        channel.MaySell(ProductId).ShouldBeFalse();
    }

    [Fact]
    public void SetCatalog_ReplacesTheWholeSet()
    {
        var channel = CreateChannel().Value;
        var other = Guid.CreateVersion7();

        channel.SetCatalog(ChannelCatalogMode.ListedOnly, [ProductId, other]).IsSuccess.ShouldBeTrue();
        channel.Catalog.Count.ShouldBe(2);

        // Replacement rather than merge, so withdrawing a product is expressible at all.
        channel.SetCatalog(ChannelCatalogMode.ListedOnly, [other]).IsSuccess.ShouldBeTrue();
        channel.Catalog.Count.ShouldBe(1);
        channel.MaySell(ProductId).ShouldBeFalse();
        channel.MaySell(other).ShouldBeTrue();
    }

    [Fact]
    public void SetCatalog_WithEmptyListUnderListedOnly_WithdrawsEverything()
    {
        var channel = CreateChannel().Value;
        channel.SetCatalog(ChannelCatalogMode.ListedOnly, [ProductId]);

        // The case a delta API cannot express, which is why the whole set is replaced (ADR 0004
        // gives the same reason for role grants).
        channel.SetCatalog(ChannelCatalogMode.ListedOnly, []).IsSuccess.ShouldBeTrue();
        channel.Catalog.ShouldBeEmpty();
        channel.MaySell(ProductId).ShouldBeFalse();
    }

    [Fact]
    public void SetCatalog_DeduplicatesRepeatedProducts()
    {
        var channel = CreateChannel().Value;

        // The owned collection's key is (ChannelId, ProductId), so a duplicate would fail at the
        // database rather than here. Refusing it silently is wrong and erroring is unhelpful: the
        // caller asked for the product to be sellable, and it is.
        channel.SetCatalog(ChannelCatalogMode.ListedOnly, [ProductId, ProductId]).IsSuccess.ShouldBeTrue();
        channel.Catalog.Count.ShouldBe(1);
    }

    [Fact]
    public void SetCatalog_ListingProductsUnderAllProducts_ReturnsNotRestricted()
    {
        var channel = CreateChannel().Value;

        // Storing a set nothing reads would leave an operator believing the channel was
        // restricted when it sells everything.
        var result = channel.SetCatalog(ChannelCatalogMode.AllProducts, [ProductId]);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(ChannelErrors.CatalogNotRestricted);
    }

    [Fact]
    public void SetCatalog_WithEmptyProductId_ReturnsCatalogProductInvalid()
    {
        var channel = CreateChannel().Value;

        var result = channel.SetCatalog(ChannelCatalogMode.ListedOnly, [Guid.Empty]);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(ChannelErrors.CatalogProductInvalid);
    }

    [Fact]
    public void IsWithinSalesWindow_WithOffset_ClosesEarly()
    {
        // A partner that stops selling 24 hours before the slot (spec section 8).
        var channel = CreateChannel(salesWindowOffsetMinutes: 24 * 60).Value;

        channel.IsWithinSalesWindow(SlotStart, SlotStart.AddDays(-2)).ShouldBeTrue();
        channel.IsWithinSalesWindow(SlotStart, SlotStart.AddHours(-24)).ShouldBeTrue();

        // One minute later the channel is closed, while the slot itself is still on sale.
        channel.IsWithinSalesWindow(SlotStart, SlotStart.AddHours(-24).AddMinutes(1)).ShouldBeFalse();
    }

    [Fact]
    public void IsWithinSalesWindow_WithNoOffset_SellsUpToTheSlotStart()
    {
        var channel = CreateChannel(salesWindowOffsetMinutes: 0).Value;

        channel.IsWithinSalesWindow(SlotStart, SlotStart).ShouldBeTrue();
        channel.IsWithinSalesWindow(SlotStart, SlotStart.AddSeconds(1)).ShouldBeFalse();
    }

    [Fact]
    public void SuspendAndActivate_AreIdempotent()
    {
        var channel = CreateChannel().Value;

        channel.Activate();
        channel.Activate();
        channel.Status.ShouldBe(ChannelStatus.Active);

        channel.Suspend();
        channel.Suspend();
        channel.Status.ShouldBe(ChannelStatus.Suspended);
    }

    [Fact]
    public void AssignToPartner_OnNonPartnerChannel_IsRefused()
    {
        var channel = CreateChannel(type: ChannelType.Kiosk).Value;

        var result = channel.AssignToPartner(Guid.CreateVersion7());

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(ChannelErrors.PartnerRequiresPartnerType);
        channel.PartnerId.ShouldBeNull();
    }

    [Fact]
    public void AssignToPartner_OnPartnerChannel_Succeeds()
    {
        var channel = CreateChannel(type: ChannelType.Partner).Value;
        var partnerId = Guid.CreateVersion7();

        channel.AssignToPartner(partnerId).IsSuccess.ShouldBeTrue();
        channel.PartnerId.ShouldBe(partnerId);
    }

    [Fact]
    public void IsComplimentary_IsTrueOnlyForInternal()
    {
        // Spec section 8: Internal admissions are "always zero-priced and audited".
        CreateChannel(type: ChannelType.Internal).Value.IsComplimentary.ShouldBeTrue();
        CreateChannel(type: ChannelType.Web).Value.IsComplimentary.ShouldBeFalse();
        CreateChannel(type: ChannelType.Partner).Value.IsComplimentary.ShouldBeFalse();
    }

    private static Ticketing.Domain.Common.Result<Channel> CreateChannel(
        string? name = "Web store",
        string? code = "WEB",
        ChannelType type = ChannelType.Web,
        ChannelPaymentMode paymentMode = ChannelPaymentMode.Collected,
        ChannelCatalogMode catalogMode = ChannelCatalogMode.AllProducts,
        int salesWindowOffsetMinutes = 0,
        int? maxTicketsPerOrder = null,
        int? holdMinutesOverride = null,
        string? rateLimitTier = null) =>
        Channel.Create(
            Org,
            name,
            code,
            type,
            paymentMode,
            catalogMode,
            salesWindowOffsetMinutes,
            maxTicketsPerOrder,
            holdMinutesOverride,
            rateLimitTier);
}
