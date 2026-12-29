using Ticketing.Domain.Common;

namespace Ticketing.Domain.Sharding;

/// <summary>What one database asks another to do.</summary>
public enum ShardTaskKind
{
    /// <summary>Turn an order's holds for one event into a sale and issue its tickets.</summary>
    Sell = 1,
}

/// <summary>How a task ended.</summary>
public enum ShardTaskOutcome
{
    /// <summary>It was done.</summary>
    Done = 1,

    /// <summary>It could not be done and never will be, such as selling units that are gone.</summary>
    Refused = 2,
}

/// <summary>
/// One event's share of an order that spans databases (docs/design/phase2-scale-out.md section 7).
/// </summary>
/// <remarks>
/// Saved in the order's database, in the same transaction as the decision that made it necessary, so a
/// process that stops at any point leaves a record of what is left to do. The event's database keeps a
/// <see cref="ShardTaskReceipt"/>, which is what makes asking twice safe.
/// </remarks>
public sealed class ShardTask : Entity
{
    /// <summary>Longest stored failure message.</summary>
    public const int MaxErrorLength = 2_000;

    private const int MaxDelaySeconds = 60;

    private ShardTask(
        Guid id,
        Guid organizationId,
        Guid orderId,
        Guid targetId,
        ShardTaskKind kind,
        string payload,
        DateTimeOffset createdAt,
        DateTimeOffset nextAttemptAt) : base(id)
    {
        OrganizationId = organizationId;
        OrderId = orderId;
        TargetId = targetId;
        Kind = kind;
        Payload = payload;
        CreatedAt = createdAt;
        NextAttemptAt = nextAttemptAt;
    }

    private ShardTask()
    {
    }

    /// <summary>Owning tenant.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>The order the task belongs to.</summary>
    public Guid OrderId { get; private set; }

    /// <summary>An id in the event's slice, which says which database to ask.</summary>
    public Guid TargetId { get; private set; }

    /// <summary>What to do.</summary>
    public ShardTaskKind Kind { get; private set; }

    /// <summary>What the task needs to know, as JSON.</summary>
    public string Payload { get; private set; } = string.Empty;

    /// <summary>When it was created, in UTC. For a sale this is when the order was paid.</summary>
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>The earliest time the worker picks it up, in UTC.</summary>
    public DateTimeOffset NextAttemptAt { get; private set; }

    /// <summary>How many attempts have failed.</summary>
    public int AttemptCount { get; private set; }

    /// <summary>Why the last attempt failed.</summary>
    public string? LastError { get; private set; }

    /// <summary>What the event's database answered, or null while it has not.</summary>
    public ShardTaskOutcome? Outcome { get; private set; }

    /// <summary>
    /// When the order was updated with the answers of all its tasks. Until then the worker keeps
    /// coming back.
    /// </summary>
    public DateTimeOffset? CompletedAt { get; private set; }

    /// <summary>Creates a task.</summary>
    /// <param name="organizationId">Owning tenant. Must not be empty.</param>
    /// <param name="orderId">The order. Must not be empty.</param>
    /// <param name="targetId">An id in the event's slice. Must not be empty.</param>
    /// <param name="kind">What to do.</param>
    /// <param name="payload">What the task needs to know, as JSON.</param>
    /// <param name="createdAt">The current time.</param>
    /// <param name="firstRetryAfter">
    /// How long the worker leaves it to the request that created it, which normally finishes it at once.
    /// </param>
    /// <returns>The task, or a validation error.</returns>
    public static Result<ShardTask> Create(
        Guid organizationId,
        Guid orderId,
        Guid targetId,
        ShardTaskKind kind,
        string? payload,
        DateTimeOffset createdAt,
        TimeSpan firstRetryAfter)
    {
        if (organizationId == Guid.Empty
            || orderId == Guid.Empty
            || targetId == Guid.Empty
            || string.IsNullOrWhiteSpace(payload))
        {
            return Result<ShardTask>.Failure(ShardTaskErrors.Incomplete);
        }

        var at = createdAt.ToUniversalTime();

        return Result<ShardTask>.Success(new ShardTask(
            RoutedId.CreateBeside(orderId),
            organizationId,
            orderId,
            targetId,
            kind,
            payload,
            at,
            at + firstRetryAfter));
    }

    /// <summary>Records what the event's database answered.</summary>
    /// <param name="outcome">The answer.</param>
    /// <returns>Success, or an error when a different answer was already recorded.</returns>
    public Result Answer(ShardTaskOutcome outcome)
    {
        if (Outcome is { } known && known != outcome)
        {
            return Result.Failure(ShardTaskErrors.AlreadyAnswered);
        }

        Outcome = outcome;
        LastError = null;

        return Result.Success();
    }

    /// <summary>Records a failed attempt and waits longer before each next one.</summary>
    /// <param name="error">What went wrong.</param>
    /// <param name="at">The current time.</param>
    /// <returns>Success, or an error when the task is already complete.</returns>
    public Result Retry(string? error, DateTimeOffset at)
    {
        if (CompletedAt is not null)
        {
            return Result.Failure(ShardTaskErrors.AlreadyComplete);
        }

        AttemptCount++;
        LastError = error is { Length: > MaxErrorLength } ? error[..MaxErrorLength] : error;
        NextAttemptAt = at.ToUniversalTime()
            + TimeSpan.FromSeconds(Math.Min(Math.Pow(2, Math.Min(AttemptCount, 10)), MaxDelaySeconds));

        return Result.Success();
    }

    /// <summary>Records that the order now reflects the answer.</summary>
    /// <param name="at">The current time.</param>
    /// <returns>Success, or an error when there is no answer yet.</returns>
    public Result Complete(DateTimeOffset at)
    {
        if (Outcome is null)
        {
            return Result.Failure(ShardTaskErrors.NotAnswered);
        }

        CompletedAt ??= at.ToUniversalTime();

        return Result.Success();
    }
}

/// <summary>Error codes raised by <see cref="ShardTask"/>.</summary>
public static class ShardTaskErrors
{
    /// <summary>A required field was missing.</summary>
    public static readonly Error Incomplete = new(
        "SHARD_TASK_INCOMPLETE",
        "A task requires an organization, an order, a target and a payload.");

    /// <summary>A different answer was already recorded.</summary>
    public static readonly Error AlreadyAnswered = new(
        "SHARD_TASK_ALREADY_ANSWERED",
        "This task already has a different answer.");

    /// <summary>The order already reflects the answer.</summary>
    public static readonly Error AlreadyComplete = new(
        "SHARD_TASK_ALREADY_COMPLETE",
        "This task is already complete.");

    /// <summary>There is no answer yet.</summary>
    public static readonly Error NotAnswered = new(
        "SHARD_TASK_NOT_ANSWERED",
        "This task has no answer yet.");
}
