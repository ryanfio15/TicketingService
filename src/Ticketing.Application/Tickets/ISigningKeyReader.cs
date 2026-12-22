using Ticketing.Domain.Tickets;

namespace Ticketing.Application.Tickets;

/// <summary>Publishes an organization's barcode verification keys (ADR 0008).</summary>
/// <remarks>
/// Read-only and public halves only. Separate from <see cref="ITicketSigner"/> because the
/// manifest needs to hand keys out, and nothing that hands keys out should be able to sign with
/// them.
/// </remarks>
public interface ISigningKeyReader
{
    /// <summary>Lists an organization's keys, current and retired.</summary>
    /// <param name="organizationId">Whose keys.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>Its keys, newest first.</returns>
    /// <remarks>
    /// Retired keys are included deliberately: they no longer sign, but a ticket issued before a
    /// rotation still carries a payload only the old key verifies, and an offline scanner has no
    /// way to ask for one later.
    /// </remarks>
    Task<IReadOnlyList<OrganizationSigningKey>> ListForOrganizationAsync(
        Guid organizationId,
        CancellationToken cancellationToken);
}
