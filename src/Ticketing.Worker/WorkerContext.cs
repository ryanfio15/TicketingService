using Ticketing.Application.Abstractions;

namespace Ticketing.Worker;

/// <summary>
/// The worker's tenant context: there isn't one.
/// </summary>
/// <remarks>
/// <para>
/// Background work is nobody's request, so there is no organization to scope to. Reporting
/// <see cref="Guid.Empty"/> makes every EF Core global query filter match no rows, which is the
/// safe answer: a job that forgets it is cross-tenant processes nothing rather than processing
/// everything.
/// </para>
/// <para>
/// A job that legitimately spans tenants — the hold expiry sweep, and the outbox dispatcher in
/// M4 — says so explicitly in its own SQL. This is the counterpart of the note in
/// <c>docs/progress.md</c> about the dispatcher needing the same escape hatch: the sweep gets by
/// without one because its single statement is hand-written and never goes through a filtered
/// <c>DbSet</c>.
/// </para>
/// </remarks>
internal sealed class NoTenantContext : ITenantContext
{
    /// <inheritdoc />
    public Guid OrganizationId => Guid.Empty;

    /// <inheritdoc />
    public Guid? ChannelId => null;

    /// <inheritdoc />
    public Guid? VenueId => null;
}

/// <summary>Actor recorded on anything the worker audits.</summary>
/// <remarks>
/// Named rather than left blank so an audit row reads "system:worker" instead of "unknown". An
/// auditor needs to tell an automatic action apart from one nobody could attribute.
/// </remarks>
internal sealed class WorkerActor : ICurrentActor
{
    /// <summary>The actor id background jobs record.</summary>
    public const string WorkerActorId = "system:worker";

    /// <inheritdoc />
    public string ActorId => WorkerActorId;
}
