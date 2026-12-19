using Ticketing.Domain.Admin;

namespace Ticketing.Application.Admin;

/// <summary>Persistence for the <see cref="AppUser"/> aggregate.</summary>
public interface IAppUserRepository
{
    /// <summary>Stages a new user for insert.</summary>
    /// <param name="user">The user to add.</param>
    void Add(AppUser user);

    /// <summary>Loads a user for modification, with their roles.</summary>
    /// <param name="id">The user id.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The tracked user, or null when they do not exist in this organization.</returns>
    Task<AppUser?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Reads one page of users, ordered by id.</summary>
    /// <param name="afterId">Exclusive lower bound from the cursor, or null to start.</param>
    /// <param name="limit">Maximum rows to return.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Up to <paramref name="limit"/> users.</returns>
    Task<IReadOnlyList<AppUser>> ListAsync(
        Guid? afterId,
        int limit,
        CancellationToken cancellationToken);

    /// <summary>Whether a record already exists for a provider subject.</summary>
    /// <param name="subject">The provider's <c>sub</c>.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>True when this organization already has a record for that subject.</returns>
    Task<bool> SubjectExistsAsync(string subject, CancellationToken cancellationToken);

    /// <summary>
    /// Counts the organization's active administrators, optionally ignoring one user.
    /// </summary>
    /// <param name="excludingId">
    /// A user to leave out of the count, so a caller can ask "how many administrators would
    /// remain if this one changed".
    /// </param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>How many other active users hold the OrgAdmin role.</returns>
    /// <remarks>
    /// Counts only active users: a disabled administrator cannot act, so they do not satisfy the
    /// requirement that the organization keeps one.
    /// </remarks>
    Task<int> CountActiveAdministratorsAsync(
        Guid? excludingId,
        CancellationToken cancellationToken);
}
