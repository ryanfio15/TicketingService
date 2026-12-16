namespace Ticketing.Domain.Common;

/// <summary>
/// Outcome of an operation that can fail for an expected business reason.
/// CLAUDE.md: exceptions are reserved for bugs and infrastructure failures, so anything a
/// caller is meant to handle comes back as a <see cref="Result"/> carrying an error code.
/// </summary>
public readonly struct Result : IEquatable<Result>
{
    private Result(bool isSuccess, Error error)
    {
        IsSuccess = isSuccess;
        Error = error;
    }

    /// <summary>True when the operation succeeded.</summary>
    public bool IsSuccess { get; }

    /// <summary>True when the operation failed for an expected business reason.</summary>
    public bool IsFailure => !IsSuccess;

    /// <summary>The failure reason, or <see cref="Error.None"/> on success.</summary>
    public Error Error { get; }

    /// <summary>Creates a successful result.</summary>
    public static Result Success() => new(true, Error.None);

    /// <summary>Creates a failed result.</summary>
    public static Result Failure(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new Result(false, error);
    }

    /// <inheritdoc />
    public bool Equals(Result other) => IsSuccess == other.IsSuccess && Error == other.Error;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Result other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(IsSuccess, Error);

    /// <summary>Equality operator.</summary>
    public static bool operator ==(Result left, Result right) => left.Equals(right);

    /// <summary>Inequality operator.</summary>
    public static bool operator !=(Result left, Result right) => !left.Equals(right);
}

/// <summary>
/// Outcome of an operation that returns a value or fails for an expected business reason.
/// </summary>
/// <typeparam name="TValue">The value produced on success.</typeparam>
public readonly struct Result<TValue> : IEquatable<Result<TValue>>
{
    private readonly TValue? _value;

    private Result(bool isSuccess, TValue? value, Error error)
    {
        IsSuccess = isSuccess;
        _value = value;
        Error = error;
    }

    /// <summary>True when the operation succeeded.</summary>
    public bool IsSuccess { get; }

    /// <summary>True when the operation failed for an expected business reason.</summary>
    public bool IsFailure => !IsSuccess;

    /// <summary>The failure reason, or <see cref="Error.None"/> on success.</summary>
    public Error Error { get; }

    /// <summary>
    /// The produced value. Reading this on a failed result is a programming error, so it
    /// throws rather than returning a default that would silently propagate.
    /// </summary>
    /// <exception cref="InvalidOperationException">The result is a failure.</exception>
    public TValue Value => IsSuccess
        ? _value!
        : throw new InvalidOperationException(
            $"Cannot read the value of a failed result. Error: {Error.Code} {Error.Message}");

    /// <summary>Creates a successful result carrying <paramref name="value"/>.</summary>
    public static Result<TValue> Success(TValue value) => new(true, value, Error.None);

    /// <summary>Creates a failed result.</summary>
    public static Result<TValue> Failure(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new Result<TValue>(false, default, error);
    }

    /// <summary>Implicitly wraps a value in a successful result.</summary>
    public static implicit operator Result<TValue>(TValue value) => Success(value);

    /// <inheritdoc />
    public bool Equals(Result<TValue> other) =>
        IsSuccess == other.IsSuccess
        && Error == other.Error
        && EqualityComparer<TValue?>.Default.Equals(_value, other._value);

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Result<TValue> other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(IsSuccess, Error, _value);

    /// <summary>Equality operator.</summary>
    public static bool operator ==(Result<TValue> left, Result<TValue> right) => left.Equals(right);

    /// <summary>Inequality operator.</summary>
    public static bool operator !=(Result<TValue> left, Result<TValue> right) => !left.Equals(right);
}
