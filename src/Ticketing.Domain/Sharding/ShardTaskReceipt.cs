using Ticketing.Domain.Common;

namespace Ticketing.Domain.Sharding;

/// <summary>
/// Proof, in the database that was asked, that a <see cref="ShardTask"/> was carried out.
/// </summary>
/// <remarks>
/// Saved in the same transaction as the work, under the task's id. A repeated task finds the receipt and
/// gets the same answer, so nothing is sold or issued twice.
/// </remarks>
public sealed class ShardTaskReceipt : Entity
{
    private ShardTaskReceipt(
        Guid taskId,
        Guid organizationId,
        Guid orderId,
        ShardTaskKind kind,
        ShardTaskOutcome outcome,
        string payload,
        DateTimeOffset at) : base(taskId)
    {
        OrganizationId = organizationId;
        OrderId = orderId;
        Kind = kind;
        Outcome = outcome;
        Payload = payload;
        At = at;
    }

    private ShardTaskReceipt()
    {
    }

    /// <summary>Owning tenant.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>The order, which is in another database.</summary>
    public Guid OrderId { get; private set; }

    /// <summary>What was asked.</summary>
    public ShardTaskKind Kind { get; private set; }

    /// <summary>What was answered.</summary>
    public ShardTaskOutcome Outcome { get; private set; }

    /// <summary>What the task said, as JSON. It names the order lines and holds the tickets came from.</summary>
    public string Payload { get; private set; } = string.Empty;

    /// <summary>When it was carried out, in UTC.</summary>
    public DateTimeOffset At { get; private set; }

    /// <summary>Creates a receipt.</summary>
    /// <param name="taskId">The task. Must not be empty.</param>
    /// <param name="organizationId">Owning tenant. Must not be empty.</param>
    /// <param name="orderId">The order. Must not be empty.</param>
    /// <param name="kind">What was asked.</param>
    /// <param name="outcome">What was answered.</param>
    /// <param name="payload">What the task said, as JSON.</param>
    /// <param name="at">The current time.</param>
    /// <returns>The receipt, or a validation error.</returns>
    public static Result<ShardTaskReceipt> Create(
        Guid taskId,
        Guid organizationId,
        Guid orderId,
        ShardTaskKind kind,
        ShardTaskOutcome outcome,
        string? payload,
        DateTimeOffset at) =>
        taskId == Guid.Empty
            || organizationId == Guid.Empty
            || orderId == Guid.Empty
            || string.IsNullOrWhiteSpace(payload)
            ? Result<ShardTaskReceipt>.Failure(ShardTaskErrors.Incomplete)
            : Result<ShardTaskReceipt>.Success(new ShardTaskReceipt(
                taskId, organizationId, orderId, kind, outcome, payload, at.ToUniversalTime()));
}
