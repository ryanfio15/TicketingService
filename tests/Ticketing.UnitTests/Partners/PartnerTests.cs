using Shouldly;
using Ticketing.Domain.Channels;
using Ticketing.Domain.Partners;

namespace Ticketing.UnitTests.Partners;

/// <summary>
/// Partner onboarding rules (spec section 12.6).
/// </summary>
[Trait("Category", "Unit")]
public sealed class PartnerTests
{
    private static readonly Guid Org = Guid.CreateVersion7();
    private static readonly DateTimeOffset Now = new(2027, 3, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Create_StartsOnboardingAndNotReadyToActivate()
    {
        var partner = CreatePartner();

        partner.IsSuccess.ShouldBeTrue();
        partner.Value.Status.ShouldBe(PartnerStatus.Onboarding);
        partner.Value.IsReadyToActivate.ShouldBeFalse();
        partner.Value.ClientId.ShouldBeNull();
    }

    [Fact]
    public void Activate_WithoutCredentials_IsRefused()
    {
        var partner = CreatePartner().Value;

        // An active partner with nothing that can authenticate is a support call, not a sale, and
        // the operator who activated it would have no reason to suspect anything was missing.
        var result = partner.Activate();

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(PartnerErrors.NotReadyToActivate);
        partner.Status.ShouldBe(PartnerStatus.Onboarding);
    }

    [Fact]
    public void Activate_AfterCredentials_Succeeds()
    {
        var partner = CreatePartner().Value;
        partner.RecordCredentials("partner-abc", Now).IsSuccess.ShouldBeTrue();

        partner.Activate().IsSuccess.ShouldBeTrue();
        partner.Status.ShouldBe(PartnerStatus.Active);
        partner.CredentialsIssuedAt.ShouldBe(Now);
    }

    [Fact]
    public void RecordCredentials_WithBlankClientId_IsRefused()
    {
        var partner = CreatePartner().Value;

        var result = partner.RecordCredentials("   ", Now);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(PartnerErrors.ClientIdInvalid);
        partner.IsReadyToActivate.ShouldBeFalse();
    }

    [Theory]
    [InlineData("http://partner.example.com/hooks")]
    [InlineData("ftp://partner.example.com/hooks")]
    public void RegisterWebhook_WithoutHttps_IsRefused(string url)
    {
        var partner = CreatePartner().Value;

        // The payload names orders and admissions. The signature proves who sent it, not that
        // nobody read it on the way.
        var result = partner.RegisterWebhook(url, [1, 2, 3], Now);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(PartnerErrors.WebhookUrlNotHttps);
        partner.WebhookUrl.ShouldBeNull();
    }

    [Fact]
    public void RegisterWebhook_WithNoSecret_IsRefused()
    {
        var partner = CreatePartner().Value;

        var result = partner.RegisterWebhook("https://partner.example.com/hooks", [], Now);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(PartnerErrors.WebhookSecretRequired);
    }

    [Fact]
    public void RegisterWebhook_ReplacingOne_OverwritesBothUrlAndSecret()
    {
        var partner = CreatePartner().Value;
        partner.RegisterWebhook("https://old.example.com/hooks", [1], Now);

        partner.RegisterWebhook("https://new.example.com/hooks", [2], Now.AddDays(1));

        // The pair has to move together: a new URL with the old secret would sign deliveries the
        // new receiver cannot verify.
        partner.WebhookUrl.ShouldBe("https://new.example.com/hooks");
        partner.WebhookSecretCiphertext.ShouldBe([2]);
        partner.WebhookRegisteredAt.ShouldBe(Now.AddDays(1));
    }

    [Fact]
    public void RemoveWebhook_ClearsEverything()
    {
        var partner = CreatePartner().Value;
        partner.RegisterWebhook("https://partner.example.com/hooks", [1], Now);

        partner.RemoveWebhook().IsSuccess.ShouldBeTrue();

        partner.WebhookUrl.ShouldBeNull();
        partner.WebhookSecretCiphertext.ShouldBeNull();
        partner.WebhookRegisteredAt.ShouldBeNull();
    }

    [Fact]
    public void IsReadyToActivate_DoesNotRequireAWebhook()
    {
        // A reseller may legitimately poll rather than subscribe, and insisting on a webhook
        // would block onboarding for one that does not want it.
        var partner = CreatePartner().Value;
        partner.RecordCredentials("partner-abc", Now);

        partner.WebhookUrl.ShouldBeNull();
        partner.IsReadyToActivate.ShouldBeTrue();
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(100.01)]
    public void Create_WithRateOutsideZeroToOneHundred_IsRefused(decimal rate)
    {
        var result = CreatePartner(ratePercent: rate);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(PartnerErrors.RateInvalid);
    }

    [Theory]
    [InlineData("not-an-address")]
    [InlineData("@example.com")]
    [InlineData("partner@")]
    [InlineData("two@at@example.com")]
    [InlineData("has space@example.com")]
    [InlineData("   ")]
    public void Create_WithoutAPlausibleEmail_IsRefused(string? email)
    {
        // Shallow on purpose: this catches a name or a blank where an address belongs, which is
        // the typo that matters, and leaves the rest to the first statement that bounces.
        var result = CreatePartner(contactEmail: email);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(PartnerErrors.ContactEmailRequired);
    }

    [Fact]
    public void Update_CannotChangeThePaymentMode()
    {
        var partner = CreatePartner(paymentMode: ChannelPaymentMode.OnAccount).Value;

        partner.Update("New name", "new@example.com", null, 12.5m).IsSuccess.ShouldBeTrue();

        // It decides which direction money flows and is baked into every statement already
        // produced, so switching it would silently restate history.
        partner.PaymentMode.ShouldBe(ChannelPaymentMode.OnAccount);
        partner.RatePercent.ShouldBe(12.5m);
    }

    [Fact]
    public void Suspend_IsIdempotentAndKeepsCredentials()
    {
        var partner = CreatePartner().Value;
        partner.RecordCredentials("partner-abc", Now);
        partner.Activate();

        partner.Suspend();
        partner.Suspend();

        partner.Status.ShouldBe(PartnerStatus.Suspended);

        // Suspension is reversible, so the credentials stay: revoking them would make resuming a
        // partner mean re-onboarding them.
        partner.ClientId.ShouldBe("partner-abc");
    }

    private static Ticketing.Domain.Common.Result<Partner> CreatePartner(
        string? legalName = "Reseller Ltd",
        string? contactEmail = "ops@reseller.example",
        string? contactPhone = null,
        ChannelPaymentMode paymentMode = ChannelPaymentMode.Collected,
        decimal ratePercent = 10m) =>
        Partner.Create(Org, legalName, contactEmail, contactPhone, paymentMode, ratePercent);
}
