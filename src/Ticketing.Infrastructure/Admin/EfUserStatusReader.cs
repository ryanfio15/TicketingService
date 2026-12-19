using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Admin;
using Ticketing.Domain.Admin;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Admin;

/// <summary>EF Core implementation of <see cref="IUserStatusReader"/>.</summary>
/// <param name="context">The write-side context, read-only here.</param>
/// <remarks>
/// One indexed seek per authorized request, served by the unique index on
/// <c>(OrganizationId, Subject)</c> that <c>AppUserConfiguration</c> already declares. The
/// organization comes from the global query filter, so a subject that exists in another tenant
/// is invisible rather than merely out of scope.
/// </remarks>
internal sealed class EfUserStatusReader(TicketingDbContext context) : IUserStatusReader
{
    /// <inheritdoc />
    public async Task<UserAccessStatus> GetStatusAsync(
        string subject,
        CancellationToken cancellationToken)
    {
        // IgnoreAutoIncludes because AppUser auto-includes its roles for the admin endpoints.
        // This path never reads them, and the join would turn a single-row seek into a
        // one-to-many fetch on every request in the API.
        var status = await context.AppUsers
            .AsNoTracking()
            .IgnoreAutoIncludes()
            .Where(u => u.Subject == subject)
            .Select(u => (AppUserStatus?)u.Status)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        return status switch
        {
            null => UserAccessStatus.NoRecord,
            AppUserStatus.Disabled => UserAccessStatus.Disabled,
            _ => UserAccessStatus.Active,
        };
    }
}
