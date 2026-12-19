using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Ticketing.Api.Errors;
using Ticketing.Application.Admin;
using Ticketing.Domain.Admin;

namespace Ticketing.Api.Middleware;

/// <summary>
/// Refuses a request from someone whose access this organization has withdrawn, even when their
/// access token is still valid (docs/design/phase1.md section 12.6, ADR 0004).
/// </summary>
/// <remarks>
/// A disabled person's token stays cryptographically valid until it expires, and the API cannot
/// un-issue it. Revoking sessions at the identity provider shortens the window but does not close
/// it, so the organization's own record of the withdrawal is what has to refuse the next request.
/// Without this check, <c>POST /users/{id}/disable</c> would report success while changing nothing
/// an attacker would notice.
///
/// This is a deny list, not an allow list. Roles are asserted by the identity provider, so a
/// subject with no local record still authorizes on its token claims; the record is consulted only
/// to take access away. That boundary is ADR 0004's, and the <see cref="UserAccessStatus"/> states
/// keep the distinction explicit.
/// </remarks>
public sealed class UserStatusMiddleware(RequestDelegate next)
{
    /// <summary>Runs the middleware.</summary>
    /// <param name="context">The request context.</param>
    /// <param name="statusReader">Reads the caller's recorded access status.</param>
    /// <returns>A task that completes when the rest of the pipeline has run.</returns>
    public async Task InvokeAsync(HttpContext context, IUserStatusReader statusReader)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(statusReader);

        if (!ShouldCheck(context, out var subject))
        {
            await next(context).ConfigureAwait(false);

            return;
        }

        var status = await statusReader
            .GetStatusAsync(subject, context.RequestAborted)
            .ConfigureAwait(false);

        if (status != UserAccessStatus.Disabled)
        {
            await next(context).ConfigureAwait(false);

            return;
        }

        // Written here rather than left to the authorization middleware, which answers with a
        // bodyless 403. Every other error in this API is an RFC 9457 document carrying a code and
        // a traceId, and an operator diagnosing a locked-out colleague needs to see which it was.
        var problem = ProblemDetailsBuilder.FromError(AppUserErrors.Disabled, context);

        context.Response.StatusCode = problem.Status!.Value;
        context.Response.ContentType = "application/problem+json";

        await context.Response.WriteAsJsonAsync(
            problem,
            options: null,
            contentType: "application/problem+json",
            context.RequestAborted).ConfigureAwait(false);
    }

    private static bool ShouldCheck(HttpContext context, out string subject)
    {
        subject = string.Empty;

        if (context.User.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        // Only endpoints that actually gate on identity. A public endpoint stays public when a
        // token happens to be attached, and no anonymous request pays for a database read.
        var endpoint = context.GetEndpoint();
        if (endpoint is null
            || endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null
            || endpoint.Metadata.GetMetadata<IAuthorizeData>() is null)
        {
            return false;
        }

        // Machine tokens identify an application, not a person, and have no user record to
        // withdraw. They authorize on scopes and are left to the authorization middleware.
        var candidate = context.User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? context.User.FindFirstValue("sub");

        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        subject = candidate;

        return true;
    }
}
