using Microsoft.Extensions.Logging;
using Ticketing.Application.Abstractions;
using Ticketing.Domain.Sharding;

namespace Ticketing.Application.Sharding;

/// <summary>Asks other databases to carry out tasks, and records what they answer.</summary>
/// <param name="shards">Reaches the other databases.</param>
/// <param name="unitOfWork">Commit point.</param>
/// <param name="timeProvider">The clock.</param>
/// <param name="logger">Diagnostics.</param>
public sealed partial class ShardTaskSender(
    IShardRunner shards,
    IUnitOfWork unitOfWork,
    TimeProvider timeProvider,
    ILogger<ShardTaskSender> logger)
{
    /// <summary>How long the worker leaves a task to the process that saved it and is already busy with it.</summary>
    public static readonly TimeSpan FirstRetryAfter = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long to wait for one database. A payment provider gives up on a webhook after about as long,
    /// and the worker continues anyway.
    /// </summary>
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Asks for every answer still missing, and saves each as it arrives.</summary>
    /// <param name="tasks">Tasks of the current shard. Nothing else may be staged.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// True when all of them are answered. A database that cannot be reached is not an error of the
    /// caller's: the task is saved, and the worker asks again.
    /// </returns>
    public async Task<bool> AskAsync(
        IReadOnlyCollection<ShardTask> tasks,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tasks);

        foreach (var task in tasks.Where(task => task.Outcome is null))
        {
            await AskAsync(task, cancellationToken).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return tasks.All(task => task.Outcome is not null);
    }

    private async Task AskAsync(ShardTask task, CancellationToken cancellationToken)
    {
        var request = new ShardTaskRequest(
            task.Id, task.OrganizationId, task.OrderId, task.Kind, task.Payload, task.CreatedAt);

        using var limited = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limited.CancelAfter(AnswerTimeout);

        try
        {
            var outcome = await shards
                .RunNearAsync<ShardTaskHandler, ShardTaskOutcome?>(
                    task.TargetId,
                    (handler, token) => handler.HandleAsync(request, token),
                    limited.Token)
                .ConfigureAwait(false);

            if (outcome is { } answer)
            {
                task.Answer(answer);
            }
            else
            {
                task.Retry("It has to wait for something else to finish.", timeProvider.GetUtcNow());
            }
        }
#pragma warning disable CA1031 // Whatever stopped this task must not stop the others.
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            NoAnswer(logger, task.Id, task.OrderId, ex);
            task.Retry(ex.Message, timeProvider.GetUtcNow());
        }
    }

    [LoggerMessage(
        EventId = 1510,
        Level = LogLevel.Warning,
        Message = "No answer to task {TaskId} of order {OrderId}. The worker tries again.")]
    private static partial void NoAnswer(ILogger logger, Guid taskId, Guid orderId, Exception exception);
}
