namespace Ticketing.Store.Services;

/// <summary>
/// What came back from a basket request: the thing asked for, or why not.
/// </summary>
/// <typeparam name="T">The contract read from the API.</typeparam>
/// <remarks>
/// A small result type rather than exceptions, for the same reason the API itself returns
/// <c>Result</c>: a basket refused because the seats have gone is an ordinary outcome of selling
/// tickets, not a fault. The <see cref="Code"/> is the API's own error code, so a page can say
/// something true about which outcome this was.
/// </remarks>
/// <param name="Value">The result, when the request succeeded.</param>
/// <param name="Code">The API's error code, when it refused and said which.</param>
public sealed record BasketResult<T>(T? Value, string? Code)
    where T : class
{
    /// <summary>Whether the request succeeded.</summary>
    public bool IsOk => Value is not null;

    /// <summary>The seats are no longer available, or were never on sale.</summary>
    public bool IsSoldOut =>
        Code is "INVENTORY_INSUFFICIENT" or "INVENTORY_POOL_NOT_FOUND" or "INVENTORY_NOT_ON_SALE";

    /// <summary>A hold lapsed while the shopper was deciding, so the basket must be rebuilt.</summary>
    public bool IsExpired => Code is "ORDER_HOLD_LAPSED" or "CART_NOT_OPEN" or "CART_NOT_FOUND";

    /// <summary>The total moved between adding the items and paying for them.</summary>
    public bool IsPriceChanged => Code is "PRICE_CHANGED";

    /// <summary>A successful result.</summary>
    /// <param name="value">What came back.</param>
    /// <returns>The result.</returns>
    public static BasketResult<T> Success(T value) => new(value, null);

    /// <summary>A refusal.</summary>
    /// <param name="code">The API's error code, when it gave one.</param>
    /// <returns>The result.</returns>
    public static BasketResult<T> Failure(string? code) => new(null, code);
}
