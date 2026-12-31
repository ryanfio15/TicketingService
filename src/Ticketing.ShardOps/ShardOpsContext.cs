using Ticketing.Application.Abstractions;
using Ticketing.Application.Orders;

namespace Ticketing.ShardOps;

/// <summary>Who this program is: nobody's request, for no organization, and not allowed to refund.</summary>
/// <remarks>The shared registrations ask for these. It never works on an order.</remarks>
internal sealed class ShardOpsContext : ITenantContext, ICurrentActor, IRefundAuthority
{
    /// <inheritdoc />
    public Guid OrganizationId => Guid.Empty;

    /// <inheritdoc />
    public Guid? ChannelId => null;

    /// <inheritdoc />
    public Guid? VenueId => null;

    /// <inheritdoc />
    public string ActorId => "system:shard-ops";

    /// <inheritdoc />
    public bool MayApprove(decimal amount) => false;
}
