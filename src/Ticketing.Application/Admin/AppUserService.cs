using Ticketing.Application.Abstractions;
using Ticketing.Application.Common;
using Ticketing.Contracts;
using Ticketing.Domain.Admin;
using Ticketing.Domain.Common;

namespace Ticketing.Application.Admin;

/// <summary>
/// User and role administration (spec section 12.6, ADR 0004).
/// </summary>
/// <param name="users">User persistence.</param>
/// <param name="statuses">What requests are checked against.</param>
/// <param name="unitOfWork">Commit point.</param>
/// <param name="auditLog">Audit trail.</param>
/// <param name="tenantContext">The organization the caller acts for.</param>
public sealed class AppUserService(
    IAppUserRepository users,
    IUserStatusReader statuses,
    IUnitOfWork unitOfWork,
    IAuditLog auditLog,
    ITenantContext tenantContext)
{
    /// <summary>Gives an existing provider subject access to the organization.</summary>
    /// <param name="request">The subject, profile and roles.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The created user, or a validation or conflict error.</returns>
    public async Task<Result<AppUserResponse>> CreateAsync(
        CreateAppUserRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var user = AppUser.Create(
            tenantContext.OrganizationId,
            request.Subject,
            request.DisplayName,
            request.Email,
            request.Roles);

        if (user.IsFailure)
        {
            return Result<AppUserResponse>.Failure(user.Error);
        }

        // Pre-checked for a clear 409. The unique index is the real guarantee against two
        // concurrent creates for one subject.
        if (await users
                .SubjectExistsAsync(user.Value.Subject, cancellationToken)
                .ConfigureAwait(false))
        {
            return Result<AppUserResponse>.Failure(AppUserErrors.SubjectTaken);
        }

        users.Add(user.Value);

        // Granting access is a sensitive action (invariant 9).
        auditLog.Record(
            nameof(AppUser),
            user.Value.Id.ToString(),
            "Created",
            after: Snapshot(user.Value));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<AppUserResponse>.Success(ToResponse(user.Value));
    }

    /// <summary>Reads one user.</summary>
    /// <param name="id">The user id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The user, or <see cref="AppUserErrors.NotFound"/>.</returns>
    public async Task<Result<AppUserResponse>> GetAsync(Guid id, CancellationToken cancellationToken)
    {
        var user = await users.GetAsync(id, cancellationToken).ConfigureAwait(false);

        return user is null
            ? Result<AppUserResponse>.Failure(AppUserErrors.NotFound)
            : Result<AppUserResponse>.Success(ToResponse(user));
    }

    /// <summary>Reads a page of users.</summary>
    /// <param name="cursor">Opaque cursor from a previous page, or null to start.</param>
    /// <param name="limit">Requested page size; clamped to the allowed range.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A page of users, or a cursor error.</returns>
    public async Task<Result<Page<AppUserResponse>>> ListAsync(
        string? cursor,
        int? limit,
        CancellationToken cancellationToken)
    {
        var afterId = Cursor.Decode(cursor);
        if (afterId.IsFailure)
        {
            return Result<Page<AppUserResponse>>.Failure(afterId.Error);
        }

        var pageSize = PageLimits.Clamp(limit);

        var rows = await users
            .ListAsync(afterId.Value, pageSize + 1, cancellationToken)
            .ConfigureAwait(false);

        var hasMore = rows.Count > pageSize;
        var items = (hasMore ? rows.Take(pageSize) : rows).Select(ToResponse).ToList();

        var nextCursor = hasMore && items.Count > 0 ? Cursor.Encode(items[^1].Id) : null;

        return Result<Page<AppUserResponse>>.Success(new Page<AppUserResponse>(items, nextCursor));
    }

    /// <summary>Updates a user's profile.</summary>
    /// <param name="id">The user id.</param>
    /// <param name="request">The requested changes.</param>
    /// <param name="expectedRowVersion">Row version from the caller's <c>If-Match</c> header.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated user, or a validation, concurrency or not-found error.</returns>
    public async Task<Result<AppUserResponse>> UpdateAsync(
        Guid id,
        UpdateAppUserRequest request,
        byte[] expectedRowVersion,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(expectedRowVersion);

        var user = await users.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return Result<AppUserResponse>.Failure(AppUserErrors.NotFound);
        }

        if (!user.RowVersion.AsSpan().SequenceEqual(expectedRowVersion))
        {
            return Result<AppUserResponse>.Failure(ConcurrencyErrors.ETagStale);
        }

        var before = Snapshot(user);

        var update = user.UpdateProfile(request.DisplayName, request.Email);
        if (update.IsFailure)
        {
            return Result<AppUserResponse>.Failure(update.Error);
        }

        auditLog.Record(nameof(AppUser), user.Id.ToString(), "Updated", before, Snapshot(user));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<AppUserResponse>.Success(ToResponse(user));
    }

    /// <summary>Replaces a user's roles.</summary>
    /// <param name="id">The user id.</param>
    /// <param name="request">The complete new role set.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The updated user, or a validation, state or not-found error.</returns>
    /// <remarks>
    /// Refuses to remove the organization's last active administrator. Without that guard an
    /// organization can be left with nobody able to grant the role back, which no amount of
    /// support access can fix from inside the API.
    /// </remarks>
    public async Task<Result<AppUserResponse>> ReplaceRolesAsync(
        Guid id,
        ReplaceRolesRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var user = await users.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return Result<AppUserResponse>.Failure(AppUserErrors.NotFound);
        }

        var before = Snapshot(user);
        var wasAdministrator = user.Status == AppUserStatus.Active
            && user.HasRole(AppUserRole.OrgAdmin);

        var replace = user.ReplaceRoles(request.Roles);
        if (replace.IsFailure)
        {
            return Result<AppUserResponse>.Failure(replace.Error);
        }

        // Checked after the new set is known, so losing the role is what triggers the guard
        // rather than merely holding it.
        if (wasAdministrator && !user.HasRole(AppUserRole.OrgAdmin))
        {
            var remaining = await users
                .CountActiveAdministratorsAsync(excludingId: id, cancellationToken)
                .ConfigureAwait(false);

            if (remaining == 0)
            {
                return Result<AppUserResponse>.Failure(AppUserErrors.LastAdministrator);
            }
        }

        // A role change is explicitly called out as a sensitive action (invariant 9).
        auditLog.Record(nameof(AppUser), user.Id.ToString(), "RolesChanged", before, Snapshot(user));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return Result<AppUserResponse>.Success(ToResponse(user));
    }

    /// <summary>Withdraws a user's access.</summary>
    /// <param name="id">The user id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The disabled user, or a state or not-found error. Idempotent.</returns>
    /// <remarks>
    /// Refuses to disable the last active administrator, for the same reason role removal does.
    /// </remarks>
    public async Task<Result<AppUserResponse>> DisableAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        var user = await users.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return Result<AppUserResponse>.Failure(AppUserErrors.NotFound);
        }

        if (user.Status == AppUserStatus.Disabled)
        {
            return Result<AppUserResponse>.Success(ToResponse(user));
        }

        if (user.HasRole(AppUserRole.OrgAdmin))
        {
            var remaining = await users
                .CountActiveAdministratorsAsync(excludingId: id, cancellationToken)
                .ConfigureAwait(false);

            if (remaining == 0)
            {
                return Result<AppUserResponse>.Failure(AppUserErrors.LastAdministrator);
            }
        }

        var before = Snapshot(user);
        user.Disable();

        auditLog.Record(nameof(AppUser), user.Id.ToString(), "Disabled", before, Snapshot(user));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        statuses.Forget(user.Subject);

        return Result<AppUserResponse>.Success(ToResponse(user));
    }

    /// <summary>Restores a disabled user's access.</summary>
    /// <param name="id">The user id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The enabled user, or not found. Idempotent.</returns>
    public async Task<Result<AppUserResponse>> EnableAsync(
        Guid id,
        CancellationToken cancellationToken)
    {
        var user = await users.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return Result<AppUserResponse>.Failure(AppUserErrors.NotFound);
        }

        if (user.Status == AppUserStatus.Active)
        {
            return Result<AppUserResponse>.Success(ToResponse(user));
        }

        var before = Snapshot(user);
        user.Enable();

        auditLog.Record(nameof(AppUser), user.Id.ToString(), "Enabled", before, Snapshot(user));

        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        statuses.Forget(user.Subject);

        return Result<AppUserResponse>.Success(ToResponse(user));
    }

    private static AppUserResponse ToResponse(AppUser user) => new(
        user.Id,
        user.Subject,
        user.DisplayName,
        user.Email,
        user.Roles.Select(r => r.Name).OrderBy(r => r, StringComparer.Ordinal).ToList(),
        user.Status,
        ETag.Format(user.RowVersion));

    private static string Snapshot(AppUser user) =>
        $$"""
        {"subject":{{Json(user.Subject)}},"displayName":{{Json(user.DisplayName)}},"roles":{{Json(Roles(user))}},"status":"{{user.Status}}"}
        """;

    private static string Roles(AppUser user) =>
        string.Join(',', user.Roles.Select(r => r.Name).OrderBy(r => r, StringComparer.Ordinal));

    private static string Json(string value) => System.Text.Json.JsonSerializer.Serialize(value);
}
