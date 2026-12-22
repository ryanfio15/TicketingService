namespace Ticketing.Api.Middleware;

/// <summary>
/// The standard security headers spec section 13 asks for.
/// </summary>
/// <remarks>
/// A small, deliberate set. This is a JSON API: it serves no HTML, sets no cookies and has no
/// browser session to protect, so most of the headers a web application needs would be cargo.
/// What is here guards against the two things that do apply — a browser being persuaded to treat
/// a response as something other than JSON, and this origin being framed by somebody else's page.
///
/// Headers rather than a package: there is no dependency to justify for four lines, and a
/// reviewer can see the whole policy at once.
/// </remarks>
/// <param name="next">The next middleware.</param>
public sealed class SecurityHeadersMiddleware(RequestDelegate next)
{
    /// <summary>Adds the headers and continues.</summary>
    /// <param name="context">The current request.</param>
    /// <returns>A task that completes when the pipeline does.</returns>
    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var headers = context.Response.Headers;

        // Stops a browser sniffing a JSON response as HTML or script, which is what turns a
        // reflected value in an error body into something executable.
        headers["X-Content-Type-Options"] = "nosniff";

        // Nothing here should ever be framed. The API has no UI, so there is no case to allow.
        headers["X-Frame-Options"] = "DENY";

        // A referrer carrying a path would leak order and ticket ids to whatever a link points
        // at. Scalar at /docs is the only thing that navigates anywhere.
        headers["Referrer-Policy"] = "no-referrer";

        // A content policy for an API that renders nothing: permit nothing. Scalar loads its own
        // assets, so /docs is exempted below rather than having the policy loosened for
        // everything.
        if (!context.Request.Path.StartsWithSegments("/docs")
            && !context.Request.Path.StartsWithSegments("/openapi"))
        {
            headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'";
        }

        return next(context);
    }
}
