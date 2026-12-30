using Microsoft.AspNetCore.Diagnostics;
using Ticketing.Domain.Sharding;
using Ticketing.Infrastructure.Persistence;
using Ticketing.Infrastructure.Sharding;

namespace Ticketing.Api.Errors;

/// <summary>
/// Converts any unhandled exception into an RFC 9457 problem document, so no stack trace or
/// framework error page ever reaches a client.
/// </summary>
/// <remarks>
/// Exceptions reaching here are bugs or infrastructure failures by definition: expected
/// business failures come back as a <c>Result</c> with an error code (CLAUDE.md).
/// </remarks>
internal sealed partial class GlobalExceptionHandler(ILogger<GlobalExceptionHandler> logger)
    : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        // A cancelled request is the client hanging up, not a server fault. Logging it as an
        // error would bury real failures in noise during a traffic spike.
        if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        // Losing an optimistic concurrency check is an expected outcome, not a fault: two
        // admins edited the same row and the second arrived with a stale token. The use case
        // has already committed to writing by then, so it surfaces as an exception, but the
        // client gets the same 412 as the pre-check and nothing is logged as an error.
        if (exception is StaleResourceException stale)
        {
            var conflict = ProblemDetailsBuilder.FromError(stale.Error, httpContext);

            httpContext.Response.StatusCode = conflict.Status!.Value;

            await httpContext.Response
                .WriteAsJsonAsync(
                    conflict,
                    options: null,
                    contentType: "application/problem+json",
                    cancellationToken)
                .ConfigureAwait(false);

            return true;
        }

        // Only for a request that was already running when the event's move began. New ones wait for it.
        if (SliceMovingException.IsCauseOf(exception))
        {
            var moving = ProblemDetailsBuilder.FromError(SliceErrors.Moving, httpContext);

            httpContext.Response.StatusCode = moving.Status!.Value;
            httpContext.Response.Headers.RetryAfter = "5";

            await httpContext.Response
                .WriteAsJsonAsync(
                    moving,
                    options: null,
                    contentType: "application/problem+json",
                    cancellationToken)
                .ConfigureAwait(false);

            return true;
        }

        var problem = ProblemDetailsBuilder.FromUnhandledException(httpContext);

        UnhandledException(
            logger,
            httpContext.Request.Method,
            httpContext.Request.Path,
            problem.Extensions[ProblemDetailsBuilder.TraceIdExtension]?.ToString(),
            exception);

        httpContext.Response.StatusCode = problem.Status!.Value;

        // The content type must be passed to WriteAsJsonAsync. Setting Response.ContentType
        // beforehand does not survive: WriteAsJsonAsync overwrites it with application/json,
        // and the response then is not an RFC 9457 problem document as far as a client's
        // content negotiation is concerned.
        await httpContext.Response
            .WriteAsJsonAsync(
                problem,
                options: null,
                contentType: "application/problem+json",
                cancellationToken)
            .ConfigureAwait(false);

        return true;
    }

    [LoggerMessage(
        EventId = 5000,
        Level = LogLevel.Error,
        Message = "Unhandled exception for {Method} {Path}. TraceId {TraceId}.")]
    private static partial void UnhandledException(
        ILogger logger,
        string method,
        string path,
        string? traceId,
        Exception exception);
}
