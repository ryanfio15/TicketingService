using Ticketing.Domain.Admin;

namespace Ticketing.Application.Admin;

/// <summary>
/// Request to give an existing identity provider subject access to this organization.
/// </summary>
/// <param name="Subject">
/// The provider's <c>sub</c> claim for someone who already exists in the provider. This endpoint
/// grants access; it does not create or invite an identity (ADR 0004).
/// </param>
/// <param name="DisplayName">Display name for admin screens and the audit trail.</param>
/// <param name="Email">Optional contact address. Not used to authenticate.</param>
/// <param name="Roles">Roles to grant. At least one.</param>
public sealed record CreateAppUserRequest(
    string? Subject,
    string? DisplayName,
    string? Email,
    IReadOnlyList<string>? Roles);

/// <summary>Request to replace a user's roles.</summary>
/// <param name="Roles">
/// The complete new set of roles, not a delta. At least one.
/// </param>
public sealed record ReplaceRolesRequest(IReadOnlyList<string>? Roles);

/// <summary>Request to update a user's profile.</summary>
/// <param name="DisplayName">New display name.</param>
/// <param name="Email">New contact address, or null to clear it.</param>
public sealed record UpdateAppUserRequest(string? DisplayName, string? Email);

/// <summary>A user as returned by the API.</summary>
/// <param name="Id">Identity of the record, not of the person.</param>
/// <param name="Subject">The identity provider's subject for this person.</param>
/// <param name="DisplayName">Display name.</param>
/// <param name="Email">Contact address, if known.</param>
/// <param name="Roles">Roles granted in this organization.</param>
/// <param name="Status">Active or Disabled.</param>
/// <param name="ETag">Concurrency token. Send it back in <c>If-Match</c> on updates.</param>
public sealed record AppUserResponse(
    Guid Id,
    string Subject,
    string DisplayName,
    string? Email,
    IReadOnlyList<string> Roles,
    AppUserStatus Status,
    string ETag);
