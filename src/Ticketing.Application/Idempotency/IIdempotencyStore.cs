using Ticketing.Domain.Common;

namespace Ticketing.Application.Idempotency;

/// <summary>What a replayed request should get back.</summary>
/// <param name="StatusCode">The status the original request produced.</param>
/// <param name="Body">The body the original request produced, as JSON.</param>
public sealed record StoredResponse(int StatusCode, string? Body);

/// <summary>What to do with a request carrying an <c>Idempotency-Key</c>.</summary>
public enum IdempotencyOutcome
{
    /// <summary>First time this key has been seen. Run the request.</summary>
    Proceed = 1,

    /// <summary>The original finished. Replay its stored response.</summary>
    Replay = 2,

    /// <summary>The original is still running. The caller gets 409.</summary>
    InProgress = 3,

    /// <summary>The key arrived with a different body. The caller gets 422.</summary>
    KeyReused = 4,
}

/// <summary>The decision about a request, and the response to replay when there is one.</summary>
/// <param name="Outcome">What the caller should do.</param>
/// <param name="Response">The stored response, set only when <see cref="Outcome"/> is Replay.</param>
public sealed record IdempotencyDecision(IdempotencyOutcome Outcome, StoredResponse? Response = null);

/// <summary>
/// Stores the outcome of requests that carry an <c>Idempotency-Key</c>
/// (docs/design/phase1.md sections 4, 9 and 13).
/// </summary>
/// <remarks>
/// <para>
/// This exists for one scenario: the client sent a checkout, the response was lost, and the client
/// retried. Without it the buyer is charged twice. Spec section 9 lists it as the handling for
/// "client times out on checkout" — the retry must return the same order and intent, never a
/// second charge.
/// </para>
/// <para>
/// Keys are scoped per client, never globally, so two tenants choosing the same key cannot collide
/// and one client cannot probe another's keys.
/// </para>
/// </remarks>
public interface IIdempotencyStore
{
    /// <summary>Claims a key for a request, or reports what to do instead.</summary>
    /// <param name="clientId">The calling client.</param>
    /// <param name="key">The client-supplied key.</param>
    /// <param name="requestHash">Hash of the request body.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Whether to run the request, replay a stored response, or refuse.</returns>
    /// <remarks>
    /// The race between two simultaneous retries is resolved by the unique index on
    /// <c>(ClientId, Key)</c> rejecting the second insert, not by a read-then-write. Two clients
    /// racing the same key would otherwise both read "not seen" and both proceed, which is the
    /// double charge this is here to prevent.
    /// </remarks>
    Task<IdempotencyDecision> BeginAsync(
        string clientId,
        string key,
        string requestHash,
        CancellationToken cancellationToken);

    /// <summary>Stores the response so later retries replay it.</summary>
    /// <param name="clientId">The calling client.</param>
    /// <param name="key">The client-supplied key.</param>
    /// <param name="response">The response the request produced.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Success, or an error when the record is missing or already completed.</returns>
    Task<Result> CompleteAsync(
        string clientId,
        string key,
        StoredResponse response,
        CancellationToken cancellationToken);

    /// <summary>Abandons a claimed key so the caller can retry.</summary>
    /// <param name="clientId">The calling client.</param>
    /// <param name="key">The client-supplied key.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Success.</returns>
    /// <remarks>
    /// Called when the request failed in a way that produced no durable effect — a validation
    /// error, or an exception before anything committed. Leaving the key claimed would mean the
    /// client could never retry a request that never happened, and would have to invent a new key
    /// for what is logically the same attempt.
    /// </remarks>
    Task<Result> AbandonAsync(string clientId, string key, CancellationToken cancellationToken);

    /// <summary>Deletes records that are no longer useful.</summary>
    /// <param name="completedBefore">Completed records created before this are purged.</param>
    /// <param name="inProgressBefore">
    /// In-progress records created before this are purged, on the assumption that the request
    /// handling them died.
    /// </param>
    /// <param name="batchSize">Most records to delete in one pass.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>How many records were deleted.</returns>
    /// <remarks>
    /// The two windows differ on purpose. A completed record is kept for a day so a late retry
    /// still replays. An in-progress record is kept only minutes: if the request holding it
    /// crashed, the key is stuck, and the client is locked out of retrying something that never
    /// completed. Clearing it lets them retry, and the saga's own guards — the provider
    /// idempotency key, and the conditional statements behind every state change — are what stop
    /// a retry doing damage if the original did somehow survive.
    /// </remarks>
    Task<int> PurgeAsync(
        DateTimeOffset completedBefore,
        DateTimeOffset inProgressBefore,
        int batchSize,
        CancellationToken cancellationToken);
}
