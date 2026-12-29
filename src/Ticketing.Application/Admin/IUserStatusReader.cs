namespace Ticketing.Application.Admin;

/// <summary>
/// What the organization's own records say about a provider subject's access.
/// </summary>
/// <remarks>
/// Three states rather than a boolean, so that "this organization has never heard of them" can
/// never be mistaken for "this organization says they are fine". The two mean different things
/// to the authorization pipeline and the difference has to survive the call.
/// </remarks>
public enum UserAccessStatus
{
    /// <summary>
    /// No record exists for this subject in this organization.
    /// </summary>
    /// <remarks>
    /// Not a refusal. Roles are asserted by the identity provider, so a token without a local
    /// record still authorizes on its claims; the local record exists to withdraw access, not to
    /// grant it (ADR 0004).
    /// </remarks>
    NoRecord = 0,

    /// <summary>A record exists and has not been withdrawn.</summary>
    Active = 1,

    /// <summary>A record exists and access has been withdrawn.</summary>
    Disabled = 2,
}

/// <summary>
/// Reads a user's access status during authorization.
/// </summary>
/// <remarks>
/// Deliberately separate from <see cref="IAppUserRepository"/>. This runs on every authorized
/// request, so it is a projection to one column with no tracking and no role join, and it must
/// not pull the write-side aggregate into the request pipeline. Answers may be up to 60 seconds old
/// (spec section 13).
/// </remarks>
public interface IUserStatusReader
{
    /// <summary>Reads the access status recorded for a provider subject.</summary>
    /// <param name="subject">The provider's <c>sub</c> claim.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>
    /// The status, scoped to the caller's organization. Subjects belonging to another
    /// organization read as <see cref="UserAccessStatus.NoRecord"/>, because the tenant query
    /// filter hides them.
    /// </returns>
    Task<UserAccessStatus> GetStatusAsync(string subject, CancellationToken cancellationToken);

    /// <summary>
    /// Drops what this instance remembers about a subject. Call it after changing their status, so the
    /// change applies here at once. Other instances notice within 60 seconds.
    /// </summary>
    /// <param name="subject">The provider's <c>sub</c> claim.</param>
    void Forget(string subject);
}
