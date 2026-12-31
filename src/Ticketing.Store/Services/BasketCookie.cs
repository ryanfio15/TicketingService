namespace Ticketing.Store.Services;

/// <summary>
/// Remembers which cart belongs to this browser, and nothing else about it (ADR 0032).
/// </summary>
/// <remarks>
/// <para>
/// The first state this storefront has ever kept about a visitor, and it is deliberately the least
/// it can be: one opaque identifier. The basket itself lives in the API, scoped to the channel this
/// storefront sells as, so the cookie is a pointer and not a copy — a shopper cannot edit their
/// basket, its prices or its holds by editing a cookie.
/// </para>
/// <para>
/// <strong><c>SameSite=Lax</c> rather than <c>Strict</c>, and the payment flow is why.</strong> A
/// shopper comes back from the provider's hosted page by a top-level redirect from another site.
/// <c>Strict</c> withholds the cookie on exactly that navigation, so every returning shopper would
/// arrive at the confirmation page as a stranger with an empty basket and no order. <c>Lax</c>
/// sends it on a top-level GET, which is what the return is, and still withholds it from
/// cross-site POSTs and embedded requests.
/// </para>
/// <para>
/// <c>HttpOnly</c> because no script needs it, and <c>Secure</c> wherever the storefront is not
/// running on a developer's own machine.
/// </para>
/// </remarks>
/// <param name="accessor">The current request, which is where a cookie can be read and written.</param>
/// <param name="environment">Says whether this is a developer's machine.</param>
public sealed class BasketCookie(IHttpContextAccessor accessor, IHostEnvironment environment)
{
    private const string Name = "ticketing_cart";
    private const string OrderName = "ticketing_order";

    /// <summary>How long a browser keeps its basket.</summary>
    /// <remarks>
    /// Longer than any hold, on purpose. The holds inside a cart lapse in minutes and the API says
    /// so when they have; a cookie that expired with them would instead lose the shopper's basket
    /// silently, which looks like the storefront forgetting rather than the tickets being released.
    /// </remarks>
    private static readonly TimeSpan Life = TimeSpan.FromDays(1);

    /// <summary>The cart this browser is carrying, if any.</summary>
    /// <returns>The cart id, or null when there is none or the value is not one.</returns>
    public Guid? Read() =>
        accessor.HttpContext?.Request.Cookies.TryGetValue(Name, out var value) == true
        && Guid.TryParse(value, out var cartId)
            ? cartId
            : null;

    /// <summary>Remembers a cart against this browser.</summary>
    /// <param name="cartId">The cart.</param>
    public void Write(Guid cartId) =>
        accessor.HttpContext?.Response.Cookies.Append(Name, cartId.ToString(), Options());

    /// <summary>Forgets the basket, once it has become an order or gone stale.</summary>
    public void Clear() => accessor.HttpContext?.Response.Cookies.Delete(Name, Options());

    /// <summary>The order this browser has just been sent away to pay for, if any.</summary>
    /// <returns>The order id, or null.</returns>
    /// <remarks>
    /// <para>
    /// Here because the provider is told a <em>fixed</em> return URL, and the order does not exist
    /// until checkout creates it — so the URL cannot carry its id, and the shopper comes back from
    /// another site with nothing to say which purchase was theirs.
    /// </para>
    /// <para>
    /// It is only ever a pointer to an order this channel can already read. Putting one in by hand
    /// shows a stranger nothing: the API scopes every order to the organization and channel of the
    /// token this storefront holds, so an id belonging to anybody else answers 404.
    /// </para>
    /// </remarks>
    public Guid? ReadOrder() =>
        accessor.HttpContext?.Request.Cookies.TryGetValue(OrderName, out var value) == true
        && Guid.TryParse(value, out var orderId)
            ? orderId
            : null;

    /// <summary>Remembers the order the shopper has gone off to pay for.</summary>
    /// <param name="orderId">The order.</param>
    public void RememberOrder(Guid orderId) =>
        accessor.HttpContext?.Response.Cookies.Append(OrderName, orderId.ToString(), Options());

    /// <summary>Forgets it, once the shopper has seen how the purchase ended.</summary>
    public void ClearOrder() => accessor.HttpContext?.Response.Cookies.Delete(OrderName, Options());

    private CookieOptions Options() => new()
    {
        HttpOnly = true,
        IsEssential = true,
        SameSite = SameSiteMode.Lax,
        Secure = !environment.IsDevelopment(),
        MaxAge = Life,
        Path = "/",
    };
}
