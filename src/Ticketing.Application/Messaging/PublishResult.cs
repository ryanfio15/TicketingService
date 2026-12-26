namespace Ticketing.Application.Messaging;

/// <summary>The result of publishing one event.</summary>
/// <param name="Outcome">What the broker did.</param>
/// <param name="Error">Why it was not accepted, or null when it was.</param>
public sealed record PublishResult(PublishOutcome Outcome, string? Error)
{
    /// <summary>The broker confirmed the event.</summary>
    public static PublishResult Accepted { get; } = new(PublishOutcome.Accepted, null);

    /// <summary>The broker could not take any event.</summary>
    /// <param name="error">What went wrong.</param>
    /// <returns>The result.</returns>
    public static PublishResult Unavailable(string error) => new(PublishOutcome.Unavailable, error);

    /// <summary>The broker refused this event.</summary>
    /// <param name="error">What the broker said.</param>
    /// <returns>The result.</returns>
    public static PublishResult Rejected(string error) => new(PublishOutcome.Rejected, error);
}
