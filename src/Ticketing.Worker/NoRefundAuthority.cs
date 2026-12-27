using Ticketing.Application.Orders;

namespace Ticketing.Worker;

/// <summary>Approves nothing: the worker finishes refunds people approved, and starts none.</summary>
internal sealed class NoRefundAuthority : IRefundAuthority
{
    /// <inheritdoc />
    public bool MayApprove(decimal amount) => false;
}
