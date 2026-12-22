namespace Ticketing.Infrastructure.Payments;

/// <summary>Which payment provider is in use, and its credentials.</summary>
/// <remarks>
/// Validated on start rather than when the gateway is first resolved. <c>IPaymentGateway</c> is a
/// singleton, and <c>StripePaymentGateway</c>'s constructor refuses to exist without a webhook
/// secret — correctly, since an unverified webhook would let anyone confirm an order. But
/// resolving it lazily meant that refusal surfaced as a <c>500</c> from <c>POST /carts</c>, an
/// endpoint with nothing to do with webhooks, because the controller that creates carts also
/// takes the checkout service. A deployment misconfigured this way should fail to start with a
/// message naming the setting, not answer 500 to a request that looks unrelated.
/// </remarks>
public sealed class PaymentsOptions
{
    /// <summary>Configuration section these settings bind to.</summary>
    public const string SectionName = "Payments";

    /// <summary>Provider name. <c>stripe</c>, or anything else for the in-memory fake.</summary>
    public string? Provider { get; set; }

    /// <summary>Stripe's secret key, required when <see cref="Provider"/> is Stripe.</summary>
    public string? StripeSecretKey { get; set; }

    /// <summary>Stripe's webhook signing secret, required when the provider is Stripe.</summary>
    public string? StripeWebhookSecret { get; set; }

    /// <summary>Whether Stripe is the configured provider.</summary>
    public bool UsesStripe =>
        string.Equals(Provider, "stripe", StringComparison.OrdinalIgnoreCase);

    /// <summary>Checks that a Stripe deployment has everything Stripe needs.</summary>
    /// <returns>The missing setting names, empty when the configuration is usable.</returns>
    public IReadOnlyList<string> MissingSettings()
    {
        if (!UsesStripe)
        {
            return [];
        }

        var missing = new List<string>(2);

        if (string.IsNullOrWhiteSpace(StripeSecretKey))
        {
            missing.Add($"{SectionName}:Stripe:SecretKey");
        }

        if (string.IsNullOrWhiteSpace(StripeWebhookSecret))
        {
            missing.Add($"{SectionName}:Stripe:WebhookSecret");
        }

        return missing;
    }
}
