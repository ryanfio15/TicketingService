using Microsoft.AspNetCore.Mvc;
using Ticketing.Api.Errors;
using Ticketing.Application.Common;
using Ticketing.Domain.Common;

namespace Ticketing.Api.Controllers;

/// <summary>
/// Shared plumbing for controllers: turning a <see cref="Result"/> into a response, and reading
/// the <c>If-Match</c> header.
/// </summary>
/// <remarks>
/// Controllers never build an error body or choose a status themselves (CLAUDE.md API
/// conventions). Everything goes through <see cref="ErrorCatalog"/> and
/// <see cref="ProblemDetailsBuilder"/> so one error code always produces one status, whichever
/// endpoint raised it.
/// </remarks>
[ApiController]
[Produces("application/json")]
public abstract class TicketingControllerBase : ControllerBase
{
    /// <summary>Converts a failed result into a problem-details response.</summary>
    /// <param name="error">The domain error.</param>
    /// <returns>A problem-details result with the mapped status code.</returns>
    protected ObjectResult Problem(Error error)
    {
        var problem = ProblemDetailsBuilder.FromError(error, HttpContext);

        return new ObjectResult(problem)
        {
            StatusCode = problem.Status,
            ContentTypes = { "application/problem+json" },
        };
    }

    /// <summary>
    /// Reads and parses the <c>If-Match</c> header for an endpoint that requires it.
    /// </summary>
    /// <returns>
    /// The row version, or a failure. A missing header is
    /// <see cref="ConcurrencyErrors.IfMatchRequired"/> (428) rather than a stale-token 412,
    /// because the client needs to be told to send the header, not to re-read the resource.
    /// </returns>
    protected Result<byte[]> ReadIfMatch() =>
        ETag.Parse(Request.Headers.IfMatch.ToString());

    /// <summary>Writes the resource's ETag onto the response.</summary>
    /// <param name="etag">The formatted entity tag.</param>
    protected void SetETag(string etag)
    {
        if (!string.IsNullOrEmpty(etag))
        {
            Response.Headers.ETag = etag;
        }
    }
}
