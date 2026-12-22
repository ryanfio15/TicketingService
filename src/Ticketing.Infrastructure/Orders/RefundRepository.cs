using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Orders;
using Ticketing.Domain.Orders;
using Ticketing.Domain.Payments;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Orders;

/// <summary>EF Core persistence for refunds.</summary>
/// <param name="context">The write-side context.</param>
internal sealed class RefundRepository(TicketingDbContext context) : IRefundRepository
{
    /// <inheritdoc />
    public void Add(Refund refund) => context.Refunds.Add(refund);

    /// <inheritdoc />
    public Task<Refund?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        context.Refunds.FirstOrDefaultAsync(r => r.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Refund>> ListByOrderAsync(
        Guid orderId,
        CancellationToken cancellationToken) =>
        await context.Refunds
            .Where(r => r.OrderId == orderId)
            .OrderBy(r => r.CreatedAt)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Refund>> ListFailedAsync(
        int limit,
        CancellationToken cancellationToken) =>
        await context.Refunds
            // Cross-tenant: the finance queue is a platform-operator view, and a refund the
            // provider refused is money owed whichever organization sold the ticket.
            .IgnoreQueryFilters()
            .Where(r => r.Status == RefundStatus.Failed)
            .OrderBy(r => r.CreatedAt)
            .Take(limit)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Refund>> ListPendingOlderThanAsync(
        DateTimeOffset olderThan,
        int limit,
        CancellationToken cancellationToken) =>
        await context.Refunds
            // Cross-tenant, like the failed queue: a refund that never reached the provider is
            // money owed whichever organization sold the ticket, and the sweep has no tenant.
            .IgnoreQueryFilters()
            .Where(r => r.Status == RefundStatus.Pending && r.CreatedAt < olderThan)
            .OrderBy(r => r.CreatedAt)
            .Take(limit)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public Task<string?> FindProviderRefAsync(Guid orderId, CancellationToken cancellationToken) =>
        context.Payments
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(p => p.OrderId == orderId && p.Purpose == PaymentPurpose.OrderCheckout)
            .Select(p => (string?)p.ProviderRef)
            .FirstOrDefaultAsync(cancellationToken);

    /// <inheritdoc />
    public Task SaveAsync(Refund refund, CancellationToken cancellationToken) =>
        context.SaveChangesAsync(cancellationToken);
}
