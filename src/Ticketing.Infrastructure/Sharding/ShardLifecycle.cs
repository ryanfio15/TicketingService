using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Ticketing.Application.Sharding;
using Ticketing.Domain.Common;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Reporting;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>
/// Adds, empties and removes shards (docs/design/phase2-scale-out.md section 5, ADR 0025).
/// </summary>
/// <param name="catalog">The shards in use.</param>
/// <param name="servers">Creates and deletes the databases.</param>
/// <param name="mover">Moves events away from a shard that is being emptied.</param>
/// <param name="context">Only for its model, which lists the tables.</param>
/// <param name="services">Runs work on a new shard.</param>
/// <param name="options">How to reach shards, and what a new one can carry.</param>
/// <param name="timeProvider">The clock.</param>
/// <param name="logger">Diagnostics.</param>
/// <remarks>
/// Each method takes a shard one state further, if it can, and can be repeated after it was stopped anywhere. It
/// never decides whether that is a good idea: a person does (ADR 0028).
/// </remarks>
public sealed partial class ShardLifecycle(
    ShardCatalog catalog,
    IShardServers servers,
    SliceMover mover,
    TicketingDbContext context,
    IServiceScopeFactory services,
    IOptions<ShardPoolOptions> options,
    TimeProvider timeProvider,
    ILogger<ShardLifecycle> logger)
{
    /// <summary>
    /// How long a shard is ready before it gets events. By then every process knows it, and sends it the venues
    /// and channels that are edited.
    /// </summary>
    internal static readonly TimeSpan KnownAfter = TimeSpan.FromSeconds(15);

    /// <summary>Puts the shards of the settings on the list, if they are not on it.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task that completes when they are.</returns>
    public async Task ListConfiguredAsync(CancellationToken cancellationToken)
    {
        await using var control = Control();

        foreach (var shard in catalog.Configured)
        {
            await control.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO Shards (Name, State, RatedOrdersPerSecond, IsConfigured, CreatedAt, ChangedAt)
                SELECT @Name, N'Active', @Rated, 1, @Now, @Now
                WHERE  NOT EXISTS (SELECT 1 FROM Shards WITH (UPDLOCK, HOLDLOCK) WHERE Name = @Name);
                """,
                new { shard.Name, Rated = options.Value.RatedOrdersPerSecond, Now = timeProvider.GetUtcNow() },
                cancellationToken: cancellationToken)).ConfigureAwait(false);
        }
    }

    /// <summary>Puts a new shard on the list. <see cref="ProvisionAsync"/> creates it.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Its name.</returns>
    public async Task<string> AddAsync(CancellationToken cancellationToken)
    {
        await using var control = Control();

        // Removed shards stay on the list, so a number is never used twice.
        return await control.QuerySingleAsync<string>(new CommandDefinition(
            """
            INSERT INTO Shards (Name, State, RatedOrdersPerSecond, IsConfigured, CreatedAt, ChangedAt)
            OUTPUT inserted.Name
            SELECT CONCAT(@Prefix, 1 + ISNULL(MAX(TRY_CAST(SUBSTRING(Name, LEN(@Prefix) + 1, 64) AS int)), 0)),
                   N'Provisioning', @Rated, 0, @Now, @Now
            FROM   Shards WITH (TABLOCKX, HOLDLOCK)
            WHERE  Name LIKE @Prefix + N'%';
            """,
            new
            {
                Prefix = options.Value.NamePrefix,
                Rated = options.Value.RatedOrdersPerSecond,
                Now = timeProvider.GetUtcNow(),
            },
            cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>Lists every shard there is or was.</summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The shards, oldest first.</returns>
    public async Task<IReadOnlyList<ShardStatus>> ListAsync(CancellationToken cancellationToken)
    {
        await using var control = Control();

        return [.. await control.QueryAsync<ShardStatus>(new CommandDefinition(
            """
            SELECT s.Name, s.State, s.RatedOrdersPerSecond, s.ChangedAt, s.BackupPath, s.RemovalApprovedBy, s.Note,
                   (SELECT COUNT(*) FROM Slices x WHERE x.ShardName = s.Name) AS Slices
            FROM   Shards s ORDER BY s.CreatedAt, s.Name;
            """,
            cancellationToken: cancellationToken)).ConfigureAwait(false)];
    }

    /// <summary>Creates a new shard's database and makes it ready.</summary>
    /// <param name="name">The shard.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when it is ready now, false when it was not waiting for this or its server still starts.</returns>
    public async Task<bool> ProvisionAsync(string name, CancellationToken cancellationToken)
    {
        if (await ReadStateAsync(name, cancellationToken).ConfigureAwait(false) != ShardState.Provisioning)
        {
            return false;
        }

        var shard = catalog.Describe(name);

        if (!await servers.CreateAsync(shard, cancellationToken).ConfigureAwait(false))
        {
            await NoteAsync(name, "Its server is starting, or waiting for a free machine.", cancellationToken)
                .ConfigureAwait(false);

            return false;
        }

        var database = new DbContextOptionsBuilder<TicketingDbContext>();
        TicketingDbOptions.Configure(database, shard.ConnectionString);

        await using (var empty = new TicketingDbContext(database.Options, new NoTenant()))
        {
            await empty.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var connection = new SqlConnection(shard.ConnectionString))
        {
            await connection.ExecuteAsync(new CommandDefinition(
                "EXEC dbo.StartChangeTracking;", cancellationToken: cancellationToken)).ConfigureAwait(false);
        }

        await SellerLogin.CreateAsync(shard, options.Value.SellerPattern, cancellationToken)
            .ConfigureAwait(false);

        // Both before anybody can see it: reports refuse to answer while a shard was never copied.
        await CopySharedAsync(shard, cancellationToken).ConfigureAwait(false);
        await RunOnAsync<ReportingCopier>(shard, copier => copier.CopyAsync(cancellationToken))
            .ConfigureAwait(false);

        return await ChangeAsync(name, ShardState.Provisioning, ShardState.Ready, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Lets a ready shard have events.</summary>
    /// <param name="name">The shard.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when it has them from now on; false when it is not ready, or not long enough.</returns>
    public async Task<bool> ActivateAsync(string name, CancellationToken cancellationToken)
    {
        var entry = await FindAsync(name, cancellationToken).ConfigureAwait(false);

        if (entry.State != ShardState.Ready || timeProvider.GetUtcNow() - entry.ChangedAt < KnownAfter)
        {
            return false;
        }

        // What was edited before every process knew the shard.
        await CopySharedAsync(catalog.Describe(name), cancellationToken).ConfigureAwait(false);

        return await ChangeAsync(name, ShardState.Ready, ShardState.Active, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Stops a shard from getting new events. <see cref="ContinueDrainAsync"/> moves those it has.</summary>
    /// <param name="name">The shard. The control database cannot be emptied.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when it is being emptied from now on.</returns>
    public Task<bool> DrainAsync(string name, CancellationToken cancellationToken) =>
        name == ShardCatalog.ControlName
            ? throw new ArgumentException("The control database cannot be emptied.", nameof(name))
            : ChangeAsync(name, ShardState.Active, ShardState.Draining, cancellationToken);

    /// <summary>Uses a shard again that was being emptied or is empty.</summary>
    /// <param name="name">The shard.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when it gets events from now on.</returns>
    public async Task<bool> ResumeAsync(string name, CancellationToken cancellationToken) =>
        await ChangeAsync(name, ShardState.Draining, ShardState.Active, cancellationToken).ConfigureAwait(false)
        || await ChangeAsync(name, ShardState.Empty, ShardState.Active, cancellationToken).ConfigureAwait(false);

    /// <summary>Marks a shard as empty once its last event is gone.</summary>
    /// <param name="name">The shard.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The slices it still has. None when it is empty now.</returns>
    public async Task<IReadOnlyList<int>> ContinueDrainAsync(string name, CancellationToken cancellationToken)
    {
        await using var control = Control();

        var left = (await control.QueryAsync<int>(new CommandDefinition(
            """
            SELECT Id FROM Slices WHERE ShardName = @Name
            UNION
            SELECT SliceId FROM SliceMoves WHERE CompletedAt IS NULL AND @Name IN (SourceShard, TargetShard);
            """,
            new { Name = name },
            cancellationToken: cancellationToken)).ConfigureAwait(false)).AsList();

        if (left.Count == 0)
        {
            await ChangeAsync(name, ShardState.Draining, ShardState.Empty, cancellationToken)
                .ConfigureAwait(false);
        }

        return left;
    }

    /// <summary>Asks for one slice to be moved to the active shard with the fewest.</summary>
    /// <param name="slice">The slice.</param>
    /// <param name="reason">Why, for the record.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The number of the move, or <see langword="null"/> when there is nowhere to go or it moves already.</returns>
    public async Task<int?> MoveAwayAsync(int slice, string reason, CancellationToken cancellationToken)
    {
        await using var control = Control();

        var target = await control.QueryFirstOrDefaultAsync<string?>(new CommandDefinition(
            """
            SELECT TOP (1) s.Name
            FROM   Shards s
            WHERE  s.State = N'Active'
              AND  s.Name <> (SELECT ShardName FROM Slices WHERE Id = @Slice)
            ORDER BY (SELECT COUNT(*) FROM Slices x WHERE x.ShardName = s.Name), s.CreatedAt;
            """,
            new { Slice = slice },
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        return target is null
            ? null
            : await mover.RequestAsync(slice, target, reason, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Backs an empty shard up, checks the backup, and stops using the shard.</summary>
    /// <param name="name">The shard.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>What it still has to wait for. Nothing when it is archived now.</returns>
    public async Task<IReadOnlyList<string>> ArchiveAsync(string name, CancellationToken cancellationToken)
    {
        var entry = await FindAsync(name, cancellationToken).ConfigureAwait(false);

        if (entry.State != ShardState.Empty)
        {
            return [$"It is {entry.State}, not {ShardState.Empty}."];
        }

        var shard = catalog.Describe(name);
        var reasons = await FindReasonsToKeepAsync(shard, entry.ChangedAt, cancellationToken)
            .ConfigureAwait(false);

        if (reasons.Count == 0)
        {
            // The others are copies of the control database's, and the worker still writes to them.
            var tables = SliceTable.ListAll(context.Model).Select(table => table.Table.Name).ToList();

            var backup = await servers.BackUpAsync(shard, tables, cancellationToken).ConfigureAwait(false);

            await using var control = Control();
            await control.ExecuteAsync(new CommandDefinition(
                "UPDATE Shards SET BackupPath = @Backup WHERE Name = @Name;",
                new { Name = name, Backup = backup },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

            await ChangeAsync(name, ShardState.Empty, ShardState.Archived, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            await NoteAsync(name, string.Join(' ', reasons), cancellationToken).ConfigureAwait(false);
        }

        return reasons;
    }

    /// <summary>Records that a person allows an archived shard to be deleted.</summary>
    /// <param name="name">The shard.</param>
    /// <param name="approvedBy">Who allows it.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>False when it is not archived.</returns>
    public async Task<bool> ApproveRemovalAsync(
        string name,
        string approvedBy,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(approvedBy);

        await using var control = Control();

        return await control.ExecuteAsync(new CommandDefinition(
            """
            UPDATE Shards SET RemovalApprovedBy = @By, RemovalApprovedAt = @Now
            WHERE  Name = @Name AND State = N'Archived' AND BackupPath IS NOT NULL AND RemovalApprovedAt IS NULL;
            """,
            new { Name = name, By = approvedBy, Now = timeProvider.GetUtcNow() },
            cancellationToken: cancellationToken)).ConfigureAwait(false) == 1;
    }

    /// <summary>Deletes an archived shard that somebody approved. This cannot be undone.</summary>
    /// <param name="name">The shard.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when it is deleted.</returns>
    public async Task<bool> RemoveAsync(string name, CancellationToken cancellationToken)
    {
        await using var control = Control();

        // Asked here, right before deleting, and not left to the caller.
        var mayRemove = await control.ExecuteScalarAsync<int>(new CommandDefinition(
            """
            SELECT COUNT(*) FROM Shards s
            WHERE  s.Name = @Name AND s.State = N'Archived' AND s.IsConfigured = 0
              AND  s.BackupPath IS NOT NULL AND s.RemovalApprovedAt IS NOT NULL
              AND  NOT EXISTS (SELECT 1 FROM Slices x WHERE x.ShardName = s.Name)
              AND  NOT EXISTS (SELECT 1 FROM SliceMoves m
                               WHERE m.CompletedAt IS NULL AND s.Name IN (m.SourceShard, m.TargetShard));
            """,
            new { Name = name },
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        if (mayRemove != 1)
        {
            return false;
        }

        await servers.RemoveAsync(catalog.Describe(name), cancellationToken).ConfigureAwait(false);

        return await ChangeAsync(name, ShardState.Archived, ShardState.Removed, CancellationToken.None)
            .ConfigureAwait(false);
    }

    /// <summary>Everything that would be lost, or left undone, if the shard were gone.</summary>
    private async Task<IReadOnlyList<string>> FindReasonsToKeepAsync(
        Shard shard,
        DateTimeOffset emptySince,
        CancellationToken cancellationToken)
    {
        var reasons = new List<string>();
        await using var connection = new SqlConnection(shard.ConnectionString);

        async Task CheckAsync(string condition, string reason)
        {
            if (await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                $"SELECT CASE WHEN EXISTS ({condition}) THEN 1 ELSE 0 END;",
                commandTimeout: 0,
                cancellationToken: cancellationToken)).ConfigureAwait(false) == 1)
            {
                reasons.Add(reason);
            }
        }

        await CheckAsync("SELECT 1 FROM SliceOwnership", "Old copies of events are kept for some days.")
            .ConfigureAwait(false);

        if (reasons.Count > 0)
        {
            // They hide rows, so the other questions cannot be answered yet.
            return reasons;
        }

        // Not only the first slice's rows, but any. Nothing that belongs to an event may be left.
        foreach (var table in SliceTable.ListAll(context.Model))
        {
            await CheckAsync(
                table.Check == SliceCheck.Everything
                    ? $"SELECT 1 FROM [{table.Table.Name}]"
                    : $"SELECT 1 FROM [{table.Table.Name}] t WHERE {table.SliceOf} <> {RoutedId.First}",
                $"There are rows in {table.Table.Name}.").ConfigureAwait(false);
        }

        await CheckAsync(
            "SELECT 1 FROM OutboxMessages WHERE DispatchedAt IS NULL", "Messages are waiting to be sent.")
            .ConfigureAwait(false);
        await CheckAsync(
            "SELECT 1 FROM WebhookDeliveries WHERE Status = N'Pending'", "Webhooks are waiting to be sent.")
            .ConfigureAwait(false);
        await CheckAsync(
            "SELECT 1 FROM ReconciliationFindings WHERE ResolvedAt IS NULL",
            "The daily check found something that nobody has resolved.").ConfigureAwait(false);

        if (catalog.HasReportingDatabase)
        {
            await using var reporting = new SqlConnection(catalog.Reporting.ConnectionString);
            var copiedAt = await reporting.QuerySingleOrDefaultAsync<DateTimeOffset?>(new CommandDefinition(
                "SELECT CopiedAt FROM ReportingCopies WHERE ShardName = @Name;",
                new { shard.Name },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

            if (copiedAt is null || copiedAt <= emptySince)
            {
                reasons.Add("The reporting database does not have its last changes.");
            }
        }

        return reasons;
    }

    private Task CopySharedAsync(Shard shard, CancellationToken cancellationToken) =>
        RunOnAsync<SharedDataCopier>(shard, async copier =>
        {
            await copier.CopyAllAsync(cancellationToken).ConfigureAwait(false);

            return 0;
        });

    private async Task RunOnAsync<TService>(Shard shard, Func<TService, Task<long>> work)
        where TService : notnull
    {
        await using var scope = new ShardScope(shard, services).CreateAsyncScope();
        await work(scope.ServiceProvider.GetRequiredService<TService>()).ConfigureAwait(false);
    }

    private async Task<ShardStatus> FindAsync(string name, CancellationToken cancellationToken) =>
        (await ListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(shard => shard.Name == name)
        ?? throw new InvalidOperationException($"There is no shard '{name}'.");

    private async Task<ShardState> ReadStateAsync(string name, CancellationToken cancellationToken) =>
        (await FindAsync(name, cancellationToken).ConfigureAwait(false)).State;

    private async Task<bool> ChangeAsync(
        string name,
        ShardState from,
        ShardState to,
        CancellationToken cancellationToken)
    {
        await using (var control = Control())
        {
            var changed = await control.ExecuteAsync(new CommandDefinition(
                """
                UPDATE Shards SET State = @To, ChangedAt = @Now, QuietSince = NULL, Note = NULL
                WHERE  Name = @Name AND State = @From;
                """,
                new { Name = name, From = from.ToString(), To = to.ToString(), Now = timeProvider.GetUtcNow() },
                cancellationToken: cancellationToken)).ConfigureAwait(false);

            if (changed == 0)
            {
                return false;
            }
        }

        StateChanged(logger, name, from, to);
        await catalog.RefreshAsync(cancellationToken).ConfigureAwait(false);

        return true;
    }

    private async Task NoteAsync(string name, string note, CancellationToken cancellationToken)
    {
        await using var control = Control();
        await control.ExecuteAsync(new CommandDefinition(
            "UPDATE Shards SET Note = LEFT(@Note, 1000) WHERE Name = @Name;",
            new { Name = name, Note = note },
            cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    private SqlConnection Control() => new(catalog.Control.ConnectionString);

    [LoggerMessage(EventId = 1951, Level = LogLevel.Information,
        Message = "Shard {Shard} went from {From} to {To}.")]
    private static partial void StateChanged(ILogger logger, string shard, ShardState from, ShardState to);

    private sealed class NoTenant : Application.Abstractions.ITenantContext
    {
        public Guid OrganizationId => Guid.Empty;

        public Guid? ChannelId => null;

        public Guid? VenueId => null;
    }
}
