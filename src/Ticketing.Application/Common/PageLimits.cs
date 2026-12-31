namespace Ticketing.Application.Common;

// Stayed behind when Page<T> moved to Ticketing.Contracts (ADR 0029): the page shape is the
// contract, but clamping a requested limit is a rule this API applies, and a client that
// clamped for itself would simply be asking for a smaller page.
/// <summary>Limits applied to every paginated endpoint.</summary>
public static class PageLimits
{
    /// <summary>Page size used when the caller does not ask for one.</summary>
    public const int Default = 50;

    /// <summary>Largest page a caller may request (spec section 4).</summary>
    public const int Max = 200;

    /// <summary>
    /// Clamps a requested limit into the allowed range.
    /// </summary>
    /// <param name="requested">The caller's requested limit, if any.</param>
    /// <returns>A limit between 1 and <see cref="Max"/>.</returns>
    public static int Clamp(int? requested) => requested switch
    {
        null or <= 0 => Default,
        > Max => Max,
        _ => requested.Value,
    };
}
