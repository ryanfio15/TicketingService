using System.Reflection;
using Ticketing.Api.Authentication;
using Ticketing.Domain.Admin;

namespace Ticketing.IntegrationTests.Authentication;

/// <summary>
/// The role names exist in two places: the domain owns the canonical list, because the "last
/// administrator" rule is a domain rule, and the API carries the same names for policy wiring.
/// These tests fail the build if the two ever drift.
/// </summary>
/// <remarks>
/// Drift here is a security problem, not a tidiness one. A role granted under a name no policy
/// recognises silently grants nothing; a policy naming a role nobody can be granted silently
/// locks everyone out of an endpoint.
/// </remarks>
[Trait("Category", "Integration")]
public sealed class RoleNameConsistencyTests
{
    [Fact]
    public void EveryApiRoleConstant_IsARoleTheDomainDefines()
    {
        foreach (var (field, value) in ApiRoleConstants())
        {
            AppUserRole.FromName(value).IsSuccess.ShouldBeTrue(
                $"Roles.{field} is \"{value}\", which AppUserRole does not define. "
                + "A role the API gates on but nobody can be granted locks everyone out.");
        }
    }

    [Fact]
    public void EveryDomainRole_HasAMatchingApiConstant()
    {
        var apiNames = ApiRoleConstants()
            .Select(c => c.Value)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var name in AppUserRole.KnownNames)
        {
            apiNames.ShouldContain(
                name,
                $"AppUserRole defines \"{name}\" but Roles has no constant for it. "
                + "A role that can be granted but has no policy constant grants nothing.");
        }
    }

    private static List<(string Field, string Value)> ApiRoleConstants() =>
        typeof(Roles)
            .GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)
            .Where(f => f is { IsLiteral: true, IsInitOnly: false } && f.FieldType == typeof(string))
            .Select(f => (f.Name, (string)f.GetRawConstantValue()!))
            .ToList();
}
