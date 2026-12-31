using Ticketing.Application.Orders;

namespace Ticketing.UnitTests.Orders;

/// <summary>
/// Which origins a hosted checkout may return a shopper to (ADR 0032 decision 4).
/// </summary>
/// <remarks>
/// This is a security check rather than a convenience, so the cases that matter are the ones it has
/// to refuse: a return URL taken on trust is an open redirect on a payment flow, and the caller
/// holds channel credentials.
/// </remarks>
[Trait("Category", "Unit")]
public sealed class CheckoutOptionsTests
{
    [Fact]
    public void Allows_AUrlAtAConfiguredOrigin_IsTrue()
    {
        var options = Configured("https://tickets.example.com");

        options.Allows("https://tickets.example.com/order").ShouldBeTrue();
    }

    [Fact]
    public void Allows_AnyPathAtAConfiguredOrigin_IsTrue()
    {
        // The path is deliberately not part of the trust decision. Anybody who may send a shopper
        // to /order may equally send them to /anything, and a check that pretended otherwise would
        // look stricter than it is.
        var options = Configured("https://tickets.example.com");

        options.Allows("https://tickets.example.com/somewhere/else?a=1").ShouldBeTrue();
    }

    [Fact]
    public void Allows_AnotherOrigin_IsFalse()
    {
        // The case this exists for: whoever holds channel credentials pointing a payment's return
        // at a site they control.
        var options = Configured("https://tickets.example.com");

        options.Allows("https://tickets.example.com.attacker.test/order").ShouldBeFalse();
        options.Allows("https://attacker.test/order").ShouldBeFalse();
    }

    [Fact]
    public void Allows_TheSameHostOnAnotherSchemeOrPort_IsFalse()
    {
        // An origin is scheme, host and port. Allowing https://tickets.example.com must not allow
        // the plaintext one, where a return carrying anything would be readable in transit.
        var options = Configured("https://tickets.example.com");

        options.Allows("http://tickets.example.com/order").ShouldBeFalse();
        options.Allows("https://tickets.example.com:8443/order").ShouldBeFalse();
    }

    [Fact]
    public void Allows_WithNothingConfigured_IsFalse()
    {
        // The safe default, and the reason it is a decision rather than an oversight: a deployment
        // that has not said where its storefront lives must not redirect a payment anywhere.
        var options = new CheckoutOptions();

        options.Allows("https://tickets.example.com/order").ShouldBeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/order")]
    [InlineData("tickets.example.com/order")]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///etc/passwd")]
    public void Allows_AnythingThatIsNotAnAbsoluteHttpUrl_IsFalse(string? url)
    {
        // A relative URL would be resolved by the provider against its own site, and a javascript:
        // or file: URL is not a place to send anybody at all.
        var options = Configured("https://tickets.example.com");

        options.Allows(url).ShouldBeFalse();
    }

    [Fact]
    public void Allows_IsNotCaseSensitiveAboutTheHost()
    {
        // Host names are not case sensitive, so refusing on case would refuse a correct URL.
        var options = Configured("https://Tickets.Example.COM");

        options.Allows("https://tickets.example.com/order").ShouldBeTrue();
    }

    [Fact]
    public void MalformedOrigins_NamesEntriesThatAreNotOrigins()
    {
        // Found at startup, because a misspelled origin otherwise surfaces as every shopper's
        // checkout being refused -- which looks like a bug in checkout rather than a typo.
        var options = Configured("https://good.example.com", "not-a-url", "ftp://old.example.com");

        options.MalformedOrigins().ShouldBe(["not-a-url", "ftp://old.example.com"]);
    }

    [Fact]
    public void MalformedOrigins_WithNothingConfigured_IsEmpty()
    {
        // Empty is a valid configuration that refuses every hosted checkout. It must not stop a
        // deployment that sells only through partners from starting.
        new CheckoutOptions().MalformedOrigins().ShouldBeEmpty();
    }

    private static CheckoutOptions Configured(params string[] origins) =>
        new() { AllowedReturnOrigins = origins };
}
