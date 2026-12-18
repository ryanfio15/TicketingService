namespace Ticketing.Application.Abstractions;

/// <summary>
/// Who is performing the current operation, for the audit trail.
/// </summary>
/// <remarks>
/// Separate from <see cref="ITenantContext"/> because they answer different questions and have
/// different failure modes: the tenant decides which rows are visible and must fail closed,
/// while the actor only labels an audit row. Both come from the token, never the request body.
/// </remarks>
public interface ICurrentActor
{
    /// <summary>
    /// Stable identity of the caller: a user's subject for a staff token, or the client id for
    /// a machine token. Never empty — an unattributable change must not be writable.
    /// </summary>
    string ActorId { get; }
}
