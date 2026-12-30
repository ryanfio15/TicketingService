using Ticketing.Application.Abstractions;
using Ticketing.Application.Orders;

namespace Ticketing.Controller;

/// <summary>Who the controller is: nobody's request, for no organization, and not allowed to refund.</summary>
/// <remarks>The shared registrations ask for these. The controller itself never works on an order.</remarks>
internal sealed class ControllerContext : ITenantContext, ICurrentActor, IRefundAuthority
{
    /// <inheritdoc />
    public Guid OrganizationId => Guid.Empty;

    /// <inheritdoc />
    public Guid? ChannelId => null;

    /// <inheritdoc />
    public Guid? VenueId => null;

    /// <inheritdoc />
    public string ActorId => "system:controller";

    /// <inheritdoc />
    public bool MayApprove(decimal amount) => false;
}
