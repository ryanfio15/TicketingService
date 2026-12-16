using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Ticketing.Application.Abstractions;

namespace Ticketing.Infrastructure.Persistence;

/// <summary>
/// Lets <c>dotnet ef</c> build a context at design time without starting the application or
/// reaching a database. Only the model shape matters for scaffolding a migration, so the
/// connection string is a placeholder.
/// </summary>
internal sealed class TicketingDbContextFactory : IDesignTimeDbContextFactory<TicketingDbContext>
{
    public TicketingDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<TicketingDbContext>()
            .UseSqlServer("Server=design-time;Database=Ticketing;Trusted_Connection=True;")
            .Options;

        return new TicketingDbContext(options, new DesignTimeTenantContext());
    }

    /// <summary>
    /// Query filters are compiled into the model, so scaffolding needs some tenant context.
    /// An empty organization is correct here: no query is ever executed at design time.
    /// </summary>
    private sealed class DesignTimeTenantContext : ITenantContext
    {
        public Guid OrganizationId => Guid.Empty;

        public Guid? ChannelId => null;
    }
}
