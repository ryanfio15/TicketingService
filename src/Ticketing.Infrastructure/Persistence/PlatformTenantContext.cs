using Ticketing.Application.Abstractions;

namespace Ticketing.Infrastructure.Persistence;

/// <summary>
/// A tenant context fixed to one organization, for work that runs outside an HTTP request.
/// </summary>
/// <remarks>
/// <para>
/// The global query filters read <see cref="ITenantContext.OrganizationId"/> from the context
/// in scope. Inside a request that is <c>HttpContextTenantContext</c>, reading the token. The
/// seeder has no token, so it supplies the organization it is provisioning and the filters
/// then match exactly that organization's rows — including, for
/// <see cref="Domain.Organizations.Organization"/> itself, the row being seeded.
/// </para>
/// <para>
/// Note what this deliberately is not: a way to bypass tenant scoping. It narrows to one
/// organization rather than opening up all of them, so a bug here under-reads rather than
/// leaking across tenants. Genuinely cross-tenant work — the M4 outbox dispatcher, which must
/// read every organization's messages — needs the separate, explicitly named escape that
/// ADR 0002 decision 3 describes, and is not satisfied by this type.
/// </para>
/// </remarks>
/// <param name="organizationId">The organization this context acts for.</param>
public sealed class PlatformTenantContext(Guid organizationId) : ITenantContext
{
    /// <inheritdoc />
    public Guid OrganizationId { get; } = organizationId;

    /// <summary>
    /// Always null. Platform work is never confined to a sales channel; channel scoping only
    /// applies to partner tokens.
    /// </summary>
    public Guid? ChannelId => null;

    /// <inheritdoc />
    public Guid? VenueId => null;
}
