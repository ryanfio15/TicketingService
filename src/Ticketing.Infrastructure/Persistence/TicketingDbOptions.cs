using Microsoft.EntityFrameworkCore;

namespace Ticketing.Infrastructure.Persistence;

/// <summary>How every <see cref="TicketingDbContext"/> connects, whichever shard it is on.</summary>
internal static class TicketingDbOptions
{
    /// <summary>Configures a context for one database.</summary>
    /// <param name="options">The options being built.</param>
    /// <param name="connectionString">The database.</param>
    public static void Configure(DbContextOptionsBuilder options, string connectionString) =>
        options.UseSqlServer(connectionString, sql =>
        {
            // Transient SQL errors are retried around the whole transaction, so a retry never
            // repeats half a unit of work (spec section 13).
            sql.EnableRetryOnFailure(
                maxRetryCount: 5,
                maxRetryDelay: TimeSpan.FromSeconds(10),
                errorNumbersToAdd: null);

            sql.MigrationsHistoryTable("__EFMigrationsHistory");
        });
}
