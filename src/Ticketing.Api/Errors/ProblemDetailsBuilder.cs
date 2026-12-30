using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Mvc;
using Ticketing.Domain.Common;

namespace Ticketing.Api.Errors;

/// <summary>
/// Builds RFC 9457 problem documents. Every error response in the API goes through here, so
/// the shape is identical whatever produced it (docs/design/phase1.md section 4).
/// </summary>
public static class ProblemDetailsBuilder
{
    /// <summary>Base URI for the documentation page describing each error code.</summary>
    public const string TypeBaseUri = "https://docs.example.com/errors/";

    /// <summary>Extension member carrying the stable machine-readable error code.</summary>
    public const string CodeExtension = "code";

    /// <summary>Extension member carrying the trace id for support.</summary>
    public const string TraceIdExtension = "traceId";

    /// <summary>
    /// Builds a problem document for a domain error.
    /// </summary>
    /// <param name="error">The domain error.</param>
    /// <param name="httpContext">The current request, used for the instance and trace id.</param>
    /// <returns>The problem document.</returns>
    public static ProblemDetails FromError(Error error, HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(httpContext);

        var status = (int)ErrorCatalog.ToStatusCode(error);

        return Build(
            status,
            title: ReasonPhrase(status),
            detail: error.Message,
            code: error.Code,
            httpContext);
    }

    /// <summary>
    /// Builds a problem document for an unhandled exception. The exception message is never
    /// included: it can carry connection strings, SQL and internal paths. The trace id is the
    /// link to the logs that do hold the detail.
    /// </summary>
    /// <param name="httpContext">The current request.</param>
    /// <returns>The problem document.</returns>
    public static ProblemDetails FromUnhandledException(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        return Build(
            status: (int)HttpStatusCode.InternalServerError,
            title: "An unexpected error occurred",
            detail: "The request could not be completed. Quote the traceId when reporting this.",
            code: "INTERNAL_ERROR",
            httpContext);
    }

    /// <summary>Builds a problem document from explicit parts.</summary>
    /// <param name="status">HTTP status code.</param>
    /// <param name="title">Short, stable summary.</param>
    /// <param name="detail">Human-readable explanation.</param>
    /// <param name="code">Stable machine-readable error code.</param>
    /// <param name="httpContext">The current request.</param>
    /// <returns>The problem document.</returns>
    public static ProblemDetails Build(
        int status,
        string title,
        string detail,
        string code,
        HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        var problem = new ProblemDetails
        {
            Type = TypeBaseUri + Slug(code),
            Title = title,
            Status = status,
            Detail = detail,
            Instance = httpContext.Request.Path,
        };

        problem.Extensions[CodeExtension] = code;
        problem.Extensions[TraceIdExtension] =
            Activity.Current?.Id ?? httpContext.TraceIdentifier;

        return problem;
    }

    private static string Slug(string code) =>
        code.Replace('_', '-').ToLowerInvariant();

    private static string ReasonPhrase(int status) => status switch
    {
        400 => "Bad request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not found",
        409 => "Conflict",
        412 => "Precondition failed",
        422 => "Unprocessable content",
        428 => "Precondition required",
        429 => "Too many requests",
        503 => "Service unavailable",
        _ => "An unexpected error occurred",
    };
}
