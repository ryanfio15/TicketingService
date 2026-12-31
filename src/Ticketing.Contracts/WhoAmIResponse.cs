namespace Ticketing.Contracts;

/// <summary>What the API concluded about the caller from their token.</summary>
/// <param name="Subject">The user's subject identifier, for a staff token.</param>
/// <param name="ClientId">The OAuth client, for a machine token.</param>
/// <param name="OrganizationId">The tenant from the <c>org_id</c> claim, if present.</param>
/// <param name="ChannelId">The channel from the <c>channel_id</c> claim, for channel-scoped callers.</param>
/// <param name="Roles">Roles granted to the caller.</param>
/// <param name="Scopes">Scopes granted to the caller.</param>
/// <remarks>
/// The first type to move here (ADR 0029). <c>Ticketing.Admin</c> signs in and then calls
/// <c>/api/v1/whoami</c> to find out which of its own screens the caller may use, so this
/// record is deserialised by the same code that produced it. If the two had been separate
/// declarations, the first field renamed on the server would have gone unnoticed until a screen
/// showed a blank.
/// </remarks>
public sealed record WhoAmIResponse(
    string? Subject,
    string? ClientId,
    Guid? OrganizationId,
    Guid? ChannelId,
    IReadOnlyCollection<string> Roles,
    IReadOnlyCollection<string> Scopes);
