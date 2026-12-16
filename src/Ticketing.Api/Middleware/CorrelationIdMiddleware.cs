using Serilog.Context;

namespace Ticketing.Api.Middleware;

/// <summary>
/// Assigns every request a correlation id and puts it on the response and on every log line,
/// so one order can be followed across the API, SQL and the worker
/// (docs/design/phase1.md section 13).
/// </summary>
public sealed class CorrelationIdMiddleware(RequestDelegate next)
{
    /// <summary>Header carrying the correlation id, inbound and outbound.</summary>
    public const string HeaderName = "X-Correlation-Id";

    /// <summary>Runs the middleware.</summary>
    /// <param name="context">The request context.</param>
    /// <returns>A task that completes when the rest of the pipeline has run.</returns>
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var correlationId = ResolveCorrelationId(context);

        context.Items[HeaderName] = correlationId;
        context.Response.Headers[HeaderName] = correlationId;

        using (LogContext.PushProperty("CorrelationId", correlationId))
        {
            await next(context).ConfigureAwait(false);
        }
    }

    private static string ResolveCorrelationId(HttpContext context)
    {
        // Honour a caller-supplied id so a client can tie its own logs to ours, but never
        // trust it into a log or header unvalidated: cap the length and keep it to characters
        // that cannot forge a log line or split a header.
        if (context.Request.Headers.TryGetValue(HeaderName, out var supplied))
        {
            var candidate = supplied.ToString();
            if (candidate.Length is > 0 and <= 128 && candidate.All(IsSafe))
            {
                return candidate;
            }
        }

        // Fall back to the trace id so the correlation id and the distributed trace agree.
        return context.TraceIdentifier;
    }

    private static bool IsSafe(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':';
}
