namespace Ticketing.Admin.Services;

/// <summary>
/// What an API call came back with: a value, a refusal, or something to tell the person.
/// </summary>
/// <remarks>
/// The client mirror of the server's <c>Result&lt;T&gt;</c> idiom (CLAUDE.md: "Expected business
/// failures return <c>Result&lt;T&gt;</c>... Exceptions are only for bugs and infrastructure
/// failures"). <see cref="IsRefused"/> is kept separate from <see cref="Error"/> because a
/// screen shows the two differently: a refusal hides a control, an error explains itself.
/// </remarks>
/// <typeparam name="T">The response type.</typeparam>
public sealed record ApiResult<T>
{
    private ApiResult()
    {
    }

    /// <summary>The API refused the caller: a 403, which is an answer and not a fault.</summary>
    public static ApiResult<T> Refused { get; } = new() { IsRefused = true };

    /// <summary>The value, when the call succeeded.</summary>
    public T? Value { get; private init; }

    /// <summary>What to show the person, when the call failed.</summary>
    public string? Error { get; private init; }

    /// <summary>Whether the API refused the caller.</summary>
    public bool IsRefused { get; private init; }

    /// <summary>Whether the call produced a value.</summary>
    public bool IsOk => Value is not null;

    /// <summary>Wraps a successful response.</summary>
    /// <param name="value">The value returned.</param>
    /// <returns>A successful result.</returns>
    public static ApiResult<T> Ok(T value) => new() { Value = value };

    /// <summary>Wraps a failure.</summary>
    /// <param name="error">What to show the person.</param>
    /// <returns>A failed result.</returns>
    public static ApiResult<T> Failed(string error) => new() { Error = error };
}
