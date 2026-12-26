using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Ticketing.Api.Errors;
using Ticketing.Api.Serialization;
using Ticketing.Application.Abstractions;
using Ticketing.Application.Idempotency;
using Ticketing.Domain.Idempotency;

namespace Ticketing.Api.Idempotency;

/// <summary>
/// Marks an endpoint as requiring an <c>Idempotency-Key</c> header.
/// </summary>
/// <remarks>
/// CLAUDE.md requires it on carts, checkout, refunds, voids and exchanges — every POST that
/// either takes money or consumes inventory. A retry after a lost response must return the
/// original result rather than charging a second time (spec section 9).
/// </remarks>
[AttributeUsage(AttributeTargets.Method)]
public sealed class IdempotentAttribute : Attribute;

/// <summary>
/// Enforces <c>Idempotency-Key</c> on endpoints marked <see cref="IdempotentAttribute"/>.
/// </summary>
/// <param name="store">Where claimed keys and stored responses live.</param>
/// <param name="currentActor">The calling client, which keys are scoped to.</param>
/// <remarks>
/// <para>
/// A resource filter rather than an action filter, so it sits outside model binding and can
/// short-circuit a replay without the action ever running. The body is read from the request
/// stream and hashed, which is why buffering is enabled first.
/// </para>
/// <para>
/// The response is captured from the action's <see cref="IActionResult"/> rather than by wrapping
/// the response stream. That keeps the filter out of the write path, and what gets stored is the
/// object the controller returned, serialised with the same options MVC will use — so a replay is
/// byte-identical to the original rather than merely equivalent.
/// </para>
/// </remarks>
public sealed class IdempotencyFilter(
    IIdempotencyStore store,
    ICurrentActor currentActor) : IAsyncResourceFilter
{
    /// <summary>The header carrying the key.</summary>
    public const string HeaderName = "Idempotency-Key";

    /// <summary>Longest key accepted, matching the stored column.</summary>
    public const int MaxKeyLength = 200;

    /// <inheritdoc />
    public async Task OnResourceExecutionAsync(
        ResourceExecutingContext context,
        ResourceExecutionDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        if (!RequiresKey(context))
        {
            await next().ConfigureAwait(false);

            return;
        }

        var key = context.HttpContext.Request.Headers[HeaderName].ToString();

        if (string.IsNullOrWhiteSpace(key) || key.Length > MaxKeyLength)
        {
            // 400 rather than 422: the request is not well formed for this endpoint at all, and
            // no amount of reading the body would tell the client what to fix.
            context.Result = Problem(
                context,
                StatusCodes.Status400BadRequest,
                "IDEMPOTENCY_KEY_REQUIRED",
                $"This endpoint requires an {HeaderName} header of at most {MaxKeyLength} characters.");

            return;
        }

        var clientId = currentActor.ActorId;
        var hash = await HashRequestAsync(context.HttpContext).ConfigureAwait(false);

        var decision = await store
            .BeginAsync(clientId, key, hash, context.HttpContext.RequestAborted)
            .ConfigureAwait(false);

        switch (decision.Outcome)
        {
            case IdempotencyOutcome.Replay:
                Replay(context, decision.Response!);

                return;

            case IdempotencyOutcome.InProgress:
                context.Result = Problem(
                    context,
                    StatusCodes.Status409Conflict,
                    IdempotencyErrors.InProgress.Code,
                    IdempotencyErrors.InProgress.Message);

                return;

            case IdempotencyOutcome.KeyReused:
                context.Result = Problem(
                    context,
                    StatusCodes.Status422UnprocessableEntity,
                    IdempotencyErrors.KeyReusedWithDifferentBody.Code,
                    IdempotencyErrors.KeyReusedWithDifferentBody.Message);

                return;

            default:
                break;
        }

        var executed = await next().ConfigureAwait(false);

        await RecordOutcomeAsync(executed, clientId, key).ConfigureAwait(false);
    }

    private async Task RecordOutcomeAsync(
        ResourceExecutedContext executed,
        string clientId,
        string key)
    {
        // Never the request's own token. A client that has just hung up is exactly the one about
        // to retry, and cancelling this write would leave its key claimed with nothing to replay.
        var cancellationToken = CancellationToken.None;

        // An unhandled exception leaves nothing durable worth replaying, and the key must not
        // stay claimed or the client can never retry what never happened.
        if (executed.Exception is not null)
        {
            await store.AbandonAsync(clientId, key, cancellationToken).ConfigureAwait(false);

            return;
        }

        var (statusCode, body) = Describe(executed.Result);

        // Only successful outcomes are worth replaying. A 409 or 422 describes a condition that
        // may well have changed by the time the client retries, and replaying a stale refusal
        // would be worse than letting them try again.
        if (statusCode is >= 200 and < 300)
        {
            await store
                .CompleteAsync(clientId, key, new StoredResponse(statusCode, body), cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            await store.AbandonAsync(clientId, key, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool RequiresKey(ResourceExecutingContext context) =>
        context.ActionDescriptor.EndpointMetadata.OfType<IdempotentAttribute>().Any();

    private static (int StatusCode, string? Body) Describe(IActionResult? result) => result switch
    {
        ObjectResult objectResult => (
            objectResult.StatusCode ?? StatusCodes.Status200OK,
            objectResult.Value is null ? null : JsonSerializer.Serialize(objectResult.Value, JsonOptions)),
        StatusCodeResult statusResult => (statusResult.StatusCode, null),
        _ => (StatusCodes.Status200OK, null),
    };

    private static void Replay(ResourceExecutingContext context, StoredResponse response)
    {
        // Marked so a client, and anyone reading a trace, can tell a replay from a fresh result.
        // Without it an operator debugging a duplicate submission cannot see which response was
        // the real one.
        context.HttpContext.Response.Headers["Idempotency-Replayed"] = "true";

        context.Result = new ContentResult
        {
            StatusCode = response.StatusCode,
            ContentType = "application/json",
            Content = response.Body,
        };
    }

    /// <summary>Identifies the request a key was used for: where it went, and what it said.</summary>
    /// <remarks>
    /// The path matters as much as the body. Voiding two tickets for the same reason sends the
    /// same body twice, and checking out sends none at all, so a body-only hash would answer the
    /// second request with the first one's result.
    /// </remarks>
    private static async Task<string> HashRequestAsync(HttpContext httpContext)
    {
        var request = httpContext.Request;
        request.EnableBuffering();

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"{request.Method} {request.Path}\n"));
        hash.AppendData(await SHA256
            .HashDataAsync(request.Body, httpContext.RequestAborted)
            .ConfigureAwait(false));

        // Rewound so model binding reads the body the hash was taken from.
        request.Body.Position = 0;

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static ObjectResult Problem(
        ResourceExecutingContext context,
        int statusCode,
        string code,
        string detail)
    {
        var problem = ProblemDetailsBuilder.Build(
            statusCode,
            ReasonPhrase(statusCode),
            detail,
            code,
            context.HttpContext);

        return new ObjectResult(problem)
        {
            StatusCode = statusCode,
            ContentTypes = { "application/problem+json" },
        };
    }

    private static string ReasonPhrase(int statusCode) => statusCode switch
    {
        400 => "Bad request",
        409 => "Conflict",
        422 => "Unprocessable content",
        _ => "Error",
    };

    /// <summary>
    /// The options MVC serialises with, so a replay is byte-identical to the original response.
    /// Plain web defaults are not enough: they write enums as numbers, and ADR 0006 sends names.
    /// </summary>
    private static readonly JsonSerializerOptions JsonOptions = TicketingJson.Options;
}
