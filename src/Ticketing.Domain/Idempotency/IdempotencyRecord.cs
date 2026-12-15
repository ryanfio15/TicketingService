using Ticketing.Domain.Common;

namespace Ticketing.Domain.Idempotency;

/// <summary>Processing state of an <see cref="IdempotencyRecord"/>.</summary>
public enum IdempotencyStatus
{
    /// <summary>The original request is still being handled.</summary>
    InProgress = 1,

    /// <summary>The request finished and its response is stored for replay.</summary>
    Completed = 2,
}

/// <summary>
/// The stored outcome of a request that carried an <c>Idempotency-Key</c>, so a retry after a
/// lost response returns the original result instead of creating a second order or a second
/// charge (docs/design/phase1.md sections 4 and 13).
/// </summary>
public sealed class IdempotencyRecord : Entity
{
    private IdempotencyRecord(
        Guid id,
        Guid organizationId,
        string clientId,
        string key,
        string requestHash,
        DateTimeOffset createdAt) : base(id)
    {
        OrganizationId = organizationId;
        ClientId = clientId;
        Key = key;
        RequestHash = requestHash;
        Status = IdempotencyStatus.InProgress;
        CreatedAt = createdAt;
    }

    private IdempotencyRecord()
    {
    }

    /// <summary>Owning tenant.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>The calling client. Keys are scoped per client, never global.</summary>
    public string ClientId { get; private set; } = string.Empty;

    /// <summary>The client-supplied idempotency key.</summary>
    public string Key { get; private set; } = string.Empty;

    /// <summary>Hash of the request body, used to detect key reuse with different content.</summary>
    public string RequestHash { get; private set; } = string.Empty;

    /// <summary>Whether the original request is still running or has completed.</summary>
    public IdempotencyStatus Status { get; private set; }

    /// <summary>Stored HTTP status code, once completed.</summary>
    public int? ResponseCode { get; private set; }

    /// <summary>Stored response body, once completed.</summary>
    public string? ResponseBody { get; private set; }

    /// <summary>When the record was created, in UTC. Records are purged after 24 hours.</summary>
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Begins tracking a request.</summary>
    /// <param name="organizationId">Owning tenant.</param>
    /// <param name="clientId">The calling client.</param>
    /// <param name="key">The client-supplied key.</param>
    /// <param name="requestHash">Hash of the request body.</param>
    /// <param name="createdAt">Creation time. Supplied by TimeProvider.</param>
    /// <returns>The record, or a validation error.</returns>
    public static Result<IdempotencyRecord> Start(
        Guid organizationId,
        string? clientId,
        string? key,
        string? requestHash,
        DateTimeOffset createdAt)
    {
        if (organizationId == Guid.Empty
            || string.IsNullOrWhiteSpace(clientId)
            || string.IsNullOrWhiteSpace(key)
            || string.IsNullOrWhiteSpace(requestHash))
        {
            return Result<IdempotencyRecord>.Failure(IdempotencyErrors.Incomplete);
        }

        return Result<IdempotencyRecord>.Success(new IdempotencyRecord(
            NewId(),
            organizationId,
            clientId.Trim(),
            key.Trim(),
            requestHash,
            createdAt.ToUniversalTime()));
    }

    /// <summary>Stores the response so later retries replay it.</summary>
    /// <param name="responseCode">HTTP status code produced.</param>
    /// <param name="responseBody">Response body produced.</param>
    /// <returns>Success, or <see cref="IdempotencyErrors.AlreadyCompleted"/>.</returns>
    public Result Complete(int responseCode, string? responseBody)
    {
        if (Status == IdempotencyStatus.Completed)
        {
            return Result.Failure(IdempotencyErrors.AlreadyCompleted);
        }

        Status = IdempotencyStatus.Completed;
        ResponseCode = responseCode;
        ResponseBody = responseBody;
        return Result.Success();
    }

    /// <summary>
    /// Checks a retry against this record.
    /// </summary>
    /// <param name="requestHash">Hash of the retried request's body.</param>
    /// <returns>
    /// Success when the stored response may be replayed;
    /// <see cref="IdempotencyErrors.KeyReusedWithDifferentBody"/> when the same key arrives with
    /// different content, which the API surfaces as 422;
    /// <see cref="IdempotencyErrors.InProgress"/> while the original request is still running,
    /// which the API surfaces as 409.
    /// </returns>
    public Result ValidateReplay(string requestHash)
    {
        if (!string.Equals(RequestHash, requestHash, StringComparison.Ordinal))
        {
            return Result.Failure(IdempotencyErrors.KeyReusedWithDifferentBody);
        }

        return Status == IdempotencyStatus.InProgress
            ? Result.Failure(IdempotencyErrors.InProgress)
            : Result.Success();
    }
}

/// <summary>Error codes raised by <see cref="IdempotencyRecord"/>.</summary>
public static class IdempotencyErrors
{
    /// <summary>A required field was missing.</summary>
    public static readonly Error Incomplete = new(
        "IDEMPOTENCY_RECORD_INCOMPLETE",
        "An idempotency record requires an organization, client, key and request hash.");

    /// <summary>The record had already been completed.</summary>
    public static readonly Error AlreadyCompleted = new(
        "IDEMPOTENCY_RECORD_ALREADY_COMPLETED",
        "This idempotency record has already been completed.");

    /// <summary>The same key arrived with a different request body. Surfaced as 422.</summary>
    public static readonly Error KeyReusedWithDifferentBody = new(
        "IDEMPOTENCY_KEY_REUSED",
        "This idempotency key was already used with a different request body.");

    /// <summary>The original request is still running. Surfaced as 409.</summary>
    public static readonly Error InProgress = new(
        "IDEMPOTENCY_KEY_IN_PROGRESS",
        "A request with this idempotency key is still being processed.");
}
