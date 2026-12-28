using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Ticketing.Application.Abstractions;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Sharding;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Persistence;

/// <summary>The lock that keeps a background job to one worker at a time (spec section 13).</summary>
/// <remarks>
/// Each worker is a separate <see cref="SqlJobLock"/> here. They share nothing but the database,
/// which is all two real worker processes share.
/// </remarks>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class SqlJobLockTests(DatabaseFixture fixture)
{
    // Unique per test, so nothing left by one case can decide another.
    private readonly string _job = $"test-{Guid.CreateVersion7()}";

    [Fact]
    public async Task TryAcquire_WhileAnotherWorkerHoldsTheJob_IsRefusedUntilItIsReleased()
    {
        var first = CreateWorker();
        var second = CreateWorker();

        await using (var held = await first.TryAcquireAsync(_job, Token))
        {
            held.ShouldNotBeNull();
            (await second.TryAcquireAsync(_job, Token)).ShouldBeNull();
        }

        await using var afterRelease = await second.TryAcquireAsync(_job, Token);
        afterRelease.ShouldNotBeNull("a finished pass must not block the next one");
    }

    [Fact]
    public async Task TryAcquire_ForDifferentJobs_DoesNotConflict()
    {
        await using var sweep = await CreateWorker().TryAcquireAsync(_job + "-a", Token);
        await using var dispatch = await CreateWorker().TryAcquireAsync(_job + "-b", Token);

        sweep.ShouldNotBeNull();
        dispatch.ShouldNotBeNull("two workers may still share the load across jobs");
    }

    [Fact]
    public async Task TryAcquire_AfterTheHoldersSessionDies_SucceedsWithoutCleanUp()
    {
        // A worker that is killed never releases anything. The lock has to go with it.
        var held = await CreateWorker().TryAcquireAsync(_job, Token);
        held.ShouldNotBeNull();

        await using (var admin = new SqlConnection(fixture.ConnectionString))
        {
            var session = await admin.ExecuteScalarAsync<int>(
                """
                SELECT request_session_id
                FROM   sys.dm_tran_locks
                WHERE  resource_type = 'APPLICATION'
                  AND  resource_description LIKE '%' + @Prefix + '%';
                """,
                new { Prefix = $"ticketing-job:{_job}"[..32] });

            session.ShouldBeGreaterThan(0, "the lock should be visible while it is held");

            // KILL takes no parameter. The value is an integer read from the server itself.
            await admin.ExecuteAsync(
                "EXEC sp_executesql @Statement",
                new { Statement = $"KILL {session}" },
                commandType: CommandType.Text);

            // KILL returns before the session has finished going away, so wait on the lock itself.
            // Owned by a transaction that ends at once: this waits for the lock, not keeps it.
            await admin.ExecuteAsync(
                """
                BEGIN TRANSACTION;
                EXEC sp_getapplock @Resource = @Resource, @LockMode = 'Exclusive', @LockTimeout = 10000;
                COMMIT;
                """,
                new { Resource = $"ticketing-job:{_job}" });
        }

        await using var taken = await CreateWorker().TryAcquireAsync(_job, Token);
        taken.ShouldNotBeNull();

        // The dead holder's own clean-up fails quietly rather than masking the job's outcome.
        await held.DisposeAsync();
    }

    [Fact]
    public async Task TryAcquire_UnderContention_NeverAdmitsTwoWorkers()
    {
        var inside = 0;
        var overlaps = 0;
        var passes = 0;

        await Parallel.ForEachAsync(
            Enumerable.Range(0, 200),
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = Token },
            async (_, cancellationToken) =>
            {
                await using var held = await CreateWorker().TryAcquireAsync(_job, cancellationToken);

                if (held is null)
                {
                    return;
                }

                if (Interlocked.Increment(ref inside) > 1)
                {
                    Interlocked.Increment(ref overlaps);
                }

                await Task.Yield();
                Interlocked.Increment(ref passes);
                Interlocked.Decrement(ref inside);
            });

        overlaps.ShouldBe(0);
        passes.ShouldBeGreaterThan(0);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private SqlJobLock CreateWorker()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["ConnectionStrings:Ticketing"] = fixture.ConnectionString,
            })
            .Build();

        return new SqlJobLock(
            new SqlConnectionFactory(new ShardSession(new ShardCatalog(configuration))),
            NullLogger<SqlJobLock>.Instance);
    }
}
