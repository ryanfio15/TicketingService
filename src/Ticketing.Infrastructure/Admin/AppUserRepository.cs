using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Admin;
using Ticketing.Domain.Admin;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Admin;

/// <summary>EF Core implementation of <see cref="IAppUserRepository"/>.</summary>
/// <param name="context">The write-side context.</param>
internal sealed class AppUserRepository(TicketingDbContext context) : IAppUserRepository
{
    /// <inheritdoc />
    public void Add(AppUser user) => context.AppUsers.Add(user);

    /// <inheritdoc />
    public Task<AppUser?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        context.AppUsers.FirstOrDefaultAsync(u => u.Id == id, cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<AppUser>> ListAsync(
        Guid? afterId,
        int limit,
        CancellationToken cancellationToken)
    {
        var query = context.AppUsers.AsNoTracking();

        if (afterId is not null)
        {
            query = query.Where(u => u.Id > afterId.Value);
        }

        return await query
            .OrderBy(u => u.Id)
            .Take(limit)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<bool> SubjectExistsAsync(string subject, CancellationToken cancellationToken) =>
        context.AppUsers.AsNoTracking().AnyAsync(u => u.Subject == subject, cancellationToken);

    /// <inheritdoc />
    public Task<int> CountActiveAdministratorsAsync(
        Guid? excludingId,
        CancellationToken cancellationToken)
    {
        var query = context.AppUsers
            .AsNoTracking()
            .Where(u => u.Status == AppUserStatus.Active
                && u.Roles.Any(r => r.Name == AppUserRole.OrgAdminName));

        if (excludingId is not null)
        {
            query = query.Where(u => u.Id != excludingId.Value);
        }

        return query.CountAsync(cancellationToken);
    }
}
