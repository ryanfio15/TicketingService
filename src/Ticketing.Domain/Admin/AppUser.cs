using Ticketing.Domain.Common;

namespace Ticketing.Domain.Admin;

/// <summary>Whether a user may act in the organization.</summary>
public enum AppUserStatus
{
    /// <summary>May sign in and act within their roles.</summary>
    Active = 1,

    /// <summary>Withdrawn. Kept rather than deleted so the audit trail still resolves.</summary>
    Disabled = 2,
}

/// <summary>
/// The API's record of what one person may do inside one organization.
/// </summary>
/// <remarks>
/// Identity and role grants both live in the OIDC provider. This record is the organization's own
/// account of a person: that they were provisioned here, the roles they were approved for, and
/// whether their access has been withdrawn. The <see cref="Subject"/> is the provider's <c>sub</c>
/// claim, which is how a token is matched back to a person. No credential ever reaches this
/// aggregate.
///
/// <see cref="Status"/> is the half of this record that authorization enforces directly: a
/// disabled user is refused on their next request. <see cref="Roles"/> records what was approved
/// and drives the last-administrator rule, but the token's claims are what policies read
/// (ADR 0004, decision 1 and limitation 7).
/// </remarks>
public sealed class AppUser : AggregateRoot
{
    private readonly List<AppUserRole> _roles = [];

    private AppUser(
        Guid id,
        Guid organizationId,
        string subject,
        string displayName,
        string? email) : base(id)
    {
        OrganizationId = organizationId;
        Subject = subject;
        DisplayName = displayName;
        Email = email;
        Status = AppUserStatus.Active;
    }

    private AppUser()
    {
    }

    /// <summary>Owning tenant. Enforced by an EF Core global query filter.</summary>
    public Guid OrganizationId { get; private set; }

    /// <summary>
    /// The OIDC provider's subject identifier for this person, unique within the organization.
    /// </summary>
    public string Subject { get; private set; } = string.Empty;

    /// <summary>Display name, for admin screens and the audit trail.</summary>
    public string DisplayName { get; private set; } = string.Empty;

    /// <summary>Contact address, if known. Not used to authenticate.</summary>
    public string? Email { get; private set; }

    /// <summary>Whether this user may act.</summary>
    public AppUserStatus Status { get; private set; }

    /// <summary>The roles granted to this user in this organization.</summary>
    public IReadOnlyCollection<AppUserRole> Roles => _roles;

    /// <summary>Creates an active user record for an existing provider subject.</summary>
    /// <param name="organizationId">Owning tenant. Must not be empty.</param>
    /// <param name="subject">The provider's <c>sub</c>. Required, at most 128 characters.</param>
    /// <param name="displayName">Display name. Required, at most 200 characters.</param>
    /// <param name="email">Optional contact address, at most 256 characters.</param>
    /// <param name="roles">Roles to grant. At least one, each a known role name.</param>
    /// <returns>The user, or a validation error.</returns>
    public static Result<AppUser> Create(
        Guid organizationId,
        string? subject,
        string? displayName,
        string? email,
        IEnumerable<string>? roles)
    {
        if (organizationId == Guid.Empty)
        {
            return Result<AppUser>.Failure(AppUserErrors.OrganizationRequired);
        }

        var trimmedSubject = subject?.Trim();
        if (string.IsNullOrEmpty(trimmedSubject) || trimmedSubject.Length > 128)
        {
            return Result<AppUser>.Failure(AppUserErrors.SubjectRequired);
        }

        var trimmedName = displayName?.Trim();
        if (string.IsNullOrEmpty(trimmedName) || trimmedName.Length > 200)
        {
            return Result<AppUser>.Failure(AppUserErrors.DisplayNameRequired);
        }

        var trimmedEmail = email?.Trim();
        if (trimmedEmail is { Length: > 256 })
        {
            return Result<AppUser>.Failure(AppUserErrors.EmailInvalid);
        }

        var user = new AppUser(
            NewId(),
            organizationId,
            trimmedSubject,
            trimmedName,
            string.IsNullOrEmpty(trimmedEmail) ? null : trimmedEmail);

        var granted = user.ReplaceRoles(roles);

        return granted.IsFailure
            ? Result<AppUser>.Failure(granted.Error)
            : Result<AppUser>.Success(user);
    }

    /// <summary>Replaces this user's roles.</summary>
    /// <param name="roles">The complete new set. At least one, each a known role name.</param>
    /// <returns>Success, or a validation error.</returns>
    /// <remarks>
    /// A complete replacement rather than add and remove operations: a role change is reviewed
    /// and audited as "these are now their roles", and two concurrent partial edits could
    /// otherwise interleave into a set neither reviewer approved.
    ///
    /// Whether removing a role would strip the organization's last administrator is not decided
    /// here. This aggregate cannot see the other users, so that rule lives in the service, which
    /// can count them.
    /// </remarks>
    public Result ReplaceRoles(IEnumerable<string>? roles)
    {
        if (roles is null)
        {
            return Result.Failure(AppUserErrors.RolesRequired);
        }

        var normalised = new List<AppUserRole>();
        foreach (var role in roles)
        {
            var parsed = AppUserRole.FromName(role);
            if (parsed.IsFailure)
            {
                return Result.Failure(parsed.Error);
            }

            if (!normalised.Contains(parsed.Value))
            {
                normalised.Add(parsed.Value);
            }
        }

        if (normalised.Count == 0)
        {
            // A user with no roles can authenticate but do nothing, which looks like a broken
            // account rather than a deliberate state. Disable them instead.
            return Result.Failure(AppUserErrors.RolesRequired);
        }

        _roles.Clear();
        _roles.AddRange(normalised);

        return Result.Success();
    }

    /// <summary>Renames the user, or updates their contact address.</summary>
    /// <param name="displayName">New display name.</param>
    /// <param name="email">New contact address, or null to clear it.</param>
    /// <returns>Success, or a validation error.</returns>
    public Result UpdateProfile(string? displayName, string? email)
    {
        var trimmedName = displayName?.Trim();
        if (string.IsNullOrEmpty(trimmedName) || trimmedName.Length > 200)
        {
            return Result.Failure(AppUserErrors.DisplayNameRequired);
        }

        var trimmedEmail = email?.Trim();
        if (trimmedEmail is { Length: > 256 })
        {
            return Result.Failure(AppUserErrors.EmailInvalid);
        }

        DisplayName = trimmedName;
        Email = string.IsNullOrEmpty(trimmedEmail) ? null : trimmedEmail;

        return Result.Success();
    }

    /// <summary>Withdraws the user's access.</summary>
    /// <returns>Success. Idempotent.</returns>
    /// <remarks>
    /// Whether this would disable the last administrator is decided by the service, which can
    /// count the others.
    /// </remarks>
    public Result Disable()
    {
        Status = AppUserStatus.Disabled;

        return Result.Success();
    }

    /// <summary>Restores a disabled user's access.</summary>
    /// <returns>Success. Idempotent.</returns>
    public Result Enable()
    {
        Status = AppUserStatus.Active;

        return Result.Success();
    }

    /// <summary>Whether this user currently holds a role.</summary>
    /// <param name="role">The role to test.</param>
    /// <returns>True when the role is granted.</returns>
    public bool HasRole(AppUserRole role) => _roles.Contains(role);
}

/// <summary>Error codes raised by <see cref="AppUser"/>.</summary>
public static class AppUserErrors
{
    /// <summary>No owning organization was supplied.</summary>
    public static readonly Error OrganizationRequired = new(
        "APP_USER_ORGANIZATION_REQUIRED",
        "A user must belong to an organization.");

    /// <summary>The provider subject was missing or too long.</summary>
    public static readonly Error SubjectRequired = new(
        "APP_USER_SUBJECT_REQUIRED",
        "The identity provider subject is required and must be at most 128 characters.");

    /// <summary>The display name was missing, blank, or too long.</summary>
    public static readonly Error DisplayNameRequired = new(
        "APP_USER_DISPLAY_NAME_REQUIRED",
        "Display name is required and must be at most 200 characters.");

    /// <summary>The email address was too long to store.</summary>
    public static readonly Error EmailInvalid = new(
        "APP_USER_EMAIL_INVALID",
        "Email must be at most 256 characters.");

    /// <summary>No roles were supplied, or the set was empty.</summary>
    public static readonly Error RolesRequired = new(
        "APP_USER_ROLES_REQUIRED",
        "A user must have at least one role. Disable the user instead of removing every role.");

    /// <summary>A role name was not one the system defines.</summary>
    public static readonly Error RoleUnknown = new(
        "APP_USER_ROLE_UNKNOWN",
        "That role is not one this system defines.");

    /// <summary>Another record already exists for this provider subject.</summary>
    public static readonly Error SubjectTaken = new(
        "APP_USER_SUBJECT_TAKEN",
        "This organization already has a user record for that identity provider subject.");

    /// <summary>No user with that id exists in the caller's organization.</summary>
    public static readonly Error NotFound = new(
        "APP_USER_NOT_FOUND",
        "No user with that id exists.");

    /// <summary>The caller's own access has been withdrawn.</summary>
    /// <remarks>
    /// Raised during authorization, not by this aggregate. A disabled person's token stays
    /// cryptographically valid until it expires, so the organization's record of the withdrawal
    /// is what refuses the request.
    /// </remarks>
    public static readonly Error Disabled = new(
        "APP_USER_DISABLED",
        "This user's access to the organization has been withdrawn.");

    /// <summary>The change would leave the organization with no administrator.</summary>
    public static readonly Error LastAdministrator = new(
        "APP_USER_LAST_ADMINISTRATOR",
        "This organization must keep at least one active OrgAdmin. Grant the role to someone else first.");
}
