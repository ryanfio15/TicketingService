namespace Ticketing.Application.Orders;

/// <summary>
/// Which origins a hosted checkout may send a shopper back to (ADR 0032 decision 4).
/// </summary>
/// <remarks>
/// <para>
/// A return URL that is taken on trust is an open redirect on a payment flow: whoever holds a
/// channel's credentials could point the provider's "you have paid" link at a page they control,
/// which is a phishing surface rather than an inconvenience. So the caller says where it wants the
/// shopper sent, and this says whether that is somewhere this deployment recognises.
/// </para>
/// <para>
/// <strong>An empty list refuses every hosted checkout</strong>, which is the safe default and not
/// an oversight: a deployment that has not said where its storefront lives has not earned the right
/// to redirect anybody. The failure is a refused request naming the setting, never a redirect to an
/// origin nobody configured.
/// </para>
/// <para>
/// Only the origin is compared — scheme, host and port. A path is not part of the trust decision:
/// anybody who may send a shopper to <c>https://tickets.example.com/orders/1</c> may equally send
/// them to <c>https://tickets.example.com/anything</c>, and pretending otherwise would be a check
/// that looks stricter than it is.
/// </para>
/// </remarks>
public sealed class CheckoutOptions
{
    /// <summary>Configuration section these settings bind to.</summary>
    public const string SectionName = "Checkout";

    /// <summary>
    /// Origins a hosted checkout may return to, e.g. <c>https://tickets.example.com</c>.
    /// </summary>
    public IReadOnlyList<string> AllowedReturnOrigins { get; set; } = [];

    /// <summary>Checks that every configured origin is one, so a typo fails at startup.</summary>
    /// <returns>The entries that are not absolute HTTP or HTTPS origins.</returns>
    /// <remarks>
    /// Startup is the only honest place to find this. A misspelled origin otherwise surfaces as
    /// every shopper's checkout being refused, which looks like a bug in checkout.
    /// </remarks>
    public IReadOnlyList<string> MalformedOrigins() =>
        [.. AllowedReturnOrigins.Where(origin => Origin(origin) is null)];

    /// <summary>Whether a return URL may be used.</summary>
    /// <param name="url">The URL the caller asked the provider to return to.</param>
    /// <returns><see langword="true"/> when its origin is configured.</returns>
    public bool Allows(string? url)
    {
        var candidate = Origin(url);

        return candidate is not null
               && AllowedReturnOrigins.Any(allowed =>
                   string.Equals(Origin(allowed), candidate, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The scheme, host and port of an absolute HTTP URL, or null when it is not one.</summary>
    private static string? Origin(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var parsed)
        && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps)
            ? parsed.GetLeftPart(UriPartial.Authority)
            : null;
}
