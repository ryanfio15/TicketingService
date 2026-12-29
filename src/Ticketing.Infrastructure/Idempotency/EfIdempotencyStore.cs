using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Idempotency;
using Ticketing.Domain.Common;
using Ticketing.Domain.Idempotency;
using Ticketing.Infrastructure.Persistence;

namespace Ticketing.Infrastructure.Idempotency;

/// <summary>EF Core implementation of <see cref="IIdempotencyStore"/>.</summary>
/// <param name="context">The write-side context.</param>
/// <param name="tenantContext">The organization the caller acts for.</param>
/// <param name="timeProvider">The clock records are stamped with.</param>
internal sealed class EfIdempotencyStore(
    TicketingDbContext context,
    ITenantContext tenantContext,
    TimeProvider timeProvider) : IIdempotencyStore
{
    /// <summary>SQL Server error numbers for a unique index violation.</summary>
    private const int UniqueViolation = 2601;
    private const int DuplicateKey = 2627;

    /// <inheritdoc />
    public async Task<IdempotencyDecision> BeginAsync(
        string clientId,
        string key,
        string requestHash,
        CancellationToken cancellationToken)
    {
        var record = IdempotencyRecord.Start(
            tenantContext.OrganizationId,
            clientId,
            key,
            requestHash,
            timeProvider.GetUtcNow());

        if (record.IsFailure)
        {
            return new IdempotencyDecision(IdempotencyOutcome.KeyReused);
        }

        context.IdempotencyRecords.Add(record.Value);

        try
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            return new IdempotencyDecision(IdempotencyOutcome.Proceed);
        }
        catch (DbUpdateException ex) when (IsDuplicate(ex))
        {
            // The key was already claimed. Losing this race is the normal path for a retry, so
            // the insert is the check: two concurrent retries both reading "not seen" and both
            // proceeding is exactly the double charge this exists to prevent.
            context.Entry(record.Value).State = EntityState.Detached;

            return await InspectExistingAsync(clientId, key, requestHash, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task<Result> CompleteAsync(
        string clientId,
        string key,
        StoredResponse response,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(response);

        var record = await FindAsync(clientId, key, tracked: true, cancellationToken)
            .ConfigureAwait(false);

        if (record is null)
        {
            // Purged mid-request, which is possible when a request outlives the in-progress
            // window. Nothing to store; the client simply does not get a replay.
            return Result.Success();
        }

        var completed = record.Complete(response.StatusCode, response.Body);
        if (completed.IsFailure)
        {
            return completed;
        }

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result.Success();
    }

    /// <inheritdoc />
    public async Task<Result> AbandonAsync(
        string clientId,
        string key,
        CancellationToken cancellationToken)
    {
        await context.IdempotencyRecords
            .Where(r => r.ClientId == clientId
                && r.Key == key
                && r.Status == IdempotencyStatus.InProgress)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);

        return Result.Success();
    }

    /// <inheritdoc />
    public async Task<int> PurgeAsync(
        DateTimeOffset completedBefore,
        DateTimeOffset inProgressBefore,
        int batchSize,
        CancellationToken cancellationToken)
    {
        // Two statements, because one that asks for either kind reads the whole table (ADR 0018).
        var completed = await DeleteAsync(
            IdempotencyStatus.Completed, completedBefore, batchSize, cancellationToken)
            .ConfigureAwait(false);

        if (completed == batchSize)
        {
            return completed;
        }

        return completed + await DeleteAsync(
            IdempotencyStatus.InProgress, inProgressBefore, batchSize - completed, cancellationToken)
            .ConfigureAwait(false);
    }

    // Cross-tenant: the purge is the worker's housekeeping, not anybody's request, so there is
    // deliberately no organization here. SQL for ROWLOCK, which EF cannot ask for: without it the
    // delete locks whole pages, and new orders wait for them.
    private Task<int> DeleteAsync(
        IdempotencyStatus status,
        DateTimeOffset before,
        int limit,
        CancellationToken cancellationToken) =>
        context.Database.ExecuteSqlAsync(
            $"""
            DELETE TOP ({limit}) FROM IdempotencyRecords WITH (ROWLOCK)
            WHERE Status = {(int)status} AND CreatedAt < {before}
            """,
            cancellationToken);

    private static bool IsDuplicate(DbUpdateException exception) =>
        exception.InnerException is SqlException sql
        && sql.Number is UniqueViolation or DuplicateKey;

    private async Task<IdempotencyDecision> InspectExistingAsync(
        string clientId,
        string key,
        string requestHash,
        CancellationToken cancellationToken)
    {
        var existing = await FindAsync(clientId, key, tracked: false, cancellationToken)
            .ConfigureAwait(false);

        if (existing is null)
        {
            // Claimed and then purged between the failed insert and this read. Vanishingly rare,
            // and letting the request proceed is the safe reading: the alternative is refusing a
            // request whose record no longer exists.
            return new IdempotencyDecision(IdempotencyOutcome.Proceed);
        }

        var replay = existing.ValidateReplay(requestHash);

        if (replay.IsSuccess)
        {
            return new IdempotencyDecision(
                IdempotencyOutcome.Replay,
                new StoredResponse(existing.ResponseCode ?? StatusCodes.Ok, existing.ResponseBody));
        }

        return replay.Error == IdempotencyErrors.InProgress
            ? new IdempotencyDecision(IdempotencyOutcome.InProgress)
            : new IdempotencyDecision(IdempotencyOutcome.KeyReused);
    }

    private Task<IdempotencyRecord?> FindAsync(
        string clientId,
        string key,
        bool tracked,
        CancellationToken cancellationToken)
    {
        var query = context.IdempotencyRecords.AsQueryable();

        if (!tracked)
        {
            query = query.AsNoTracking();
        }

        return query.FirstOrDefaultAsync(
            r => r.ClientId == clientId && r.Key == key,
            cancellationToken);
    }

    private static class StatusCodes
    {
        public const int Ok = 200;
    }
}
