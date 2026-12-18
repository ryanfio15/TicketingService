using System.Security.Claims;
using Ticketing.Application.Abstractions;

namespace Ticketing.Api.Authentication;

/// <summary>
/// Reads the acting identity from the authenticated principal.
/// </summary>
/// <remarks>
/// A staff token identifies a person by <c>sub</c>; a machine token identifies an application by
/// <c>azp</c> or <c>client_id</c>. Either is a valid actor for the audit trail, so both are
/// accepted, with the user subject preferred when present.
/// </remarks>
/// <param name="httpContextAccessor">Access to the current request.</param>
internal sealed class HttpContextCurrentActor(IHttpContextAccessor httpContextAccessor)
    : ICurrentActor
{
    /// <summary>Actor recorded when no principal is attached to the request.</summary>
    /// <remarks>
    /// Every endpoint that writes is authorized, so this should be unreachable in practice. It
    /// exists because <c>AuditEntry.Record</c> rejects a blank actor, and an audit row reading
    /// "unknown" is more useful for diagnosis than a failed write with no trace.
    /// </remarks>
    public const string UnknownActorId = "unknown";

    /// <inheritdoc />
    public string ActorId
    {
        get
        {
            var user = httpContextAccessor.HttpContext?.User;
            if (user?.Identity?.IsAuthenticated != true)
            {
                return UnknownActorId;
            }

            var subject = user.FindFirstValue(ClaimTypes.NameIdentifier)
                ?? user.FindFirstValue("sub");

            if (!string.IsNullOrWhiteSpace(subject))
            {
                return subject;
            }

            var client = user.FindFirstValue("azp") ?? user.FindFirstValue("client_id");

            return string.IsNullOrWhiteSpace(client) ? UnknownActorId : client;
        }
    }
}
