using Shouldly;
using Ticketing.Domain.Admin;
using Ticketing.Domain.Common;

namespace Ticketing.UnitTests.Admin;

/// <summary>
/// User record and role rules. Roles decide who may do everything else, so the validation is
/// covered directly.
/// </summary>
[Trait("Category", "Unit")]
public sealed class AppUserTests
{
    private static readonly Guid Org = Guid.CreateVersion7();

    [Fact]
    public void Create_WithValidInput_StartsActive()
    {
        var result = CreateUser();

        result.IsSuccess.ShouldBeTrue();
        result.Value.Status.ShouldBe(AppUserStatus.Active);
        result.Value.Roles.Count.ShouldBe(1);
        result.Value.HasRole(AppUserRole.OrgAdmin).ShouldBeTrue();
    }

    [Fact]
    public void Create_WithNoRoles_ReturnsRolesRequired()
    {
        // A user with no roles can authenticate but do nothing, which reads as a broken account
        // rather than a deliberate state.
        var result = CreateUser(roles: []);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(AppUserErrors.RolesRequired);
    }

    [Fact]
    public void Create_WithAnUnknownRole_IsRefusedRatherThanIgnored()
    {
        // Silently dropping it would grant less than the operator approved, while reporting
        // success.
        var result = CreateUser(roles: ["OrgAdmin", "Sysadmin"]);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(AppUserErrors.RoleUnknown);
    }

    [Fact]
    public void Create_WithDuplicateRoles_StoresEachOnce()
    {
        var result = CreateUser(roles: ["OrgAdmin", "OrgAdmin", "Finance"]);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Roles.Count.ShouldBe(2);
    }

    [Fact]
    public void Create_MatchesRoleNamesCaseInsensitivelyButStoresCanonicalCasing()
    {
        var result = CreateUser(roles: ["orgadmin"]);

        result.IsSuccess.ShouldBeTrue();
        result.Value.Roles.Single().Name.ShouldBe("OrgAdmin");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Create_WithoutASubject_ReturnsSubjectRequired(string? subject)
    {
        var result = AppUser.Create(Org, subject, "Dana Admin", null, ["OrgAdmin"]);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(AppUserErrors.SubjectRequired);
    }

    [Fact]
    public void Create_WithoutADisplayName_ReturnsDisplayNameRequired()
    {
        var result = AppUser.Create(Org, "auth0|abc", "  ", null, ["OrgAdmin"]);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(AppUserErrors.DisplayNameRequired);
    }

    [Fact]
    public void ReplaceRoles_SwapsTheWholeSet()
    {
        // A replacement, not a delta: the audited record is "these are now their roles".
        var user = CreateUser(roles: ["OrgAdmin", "Finance"]).Value;

        user.ReplaceRoles(["BoxOffice"]).IsSuccess.ShouldBeTrue();

        user.Roles.Count.ShouldBe(1);
        user.HasRole(AppUserRole.OrgAdmin).ShouldBeFalse();
    }

    [Fact]
    public void ReplaceRoles_WithAnUnknownRole_LeavesTheExistingSetIntact()
    {
        var user = CreateUser().Value;

        var result = user.ReplaceRoles(["Finance", "NotARole"]);

        result.IsFailure.ShouldBeTrue();
        user.HasRole(AppUserRole.OrgAdmin).ShouldBeTrue();
        user.Roles.Count.ShouldBe(1);
    }

    [Fact]
    public void ReplaceRoles_WithAnEmptySet_LeavesTheExistingSetIntact()
    {
        var user = CreateUser().Value;

        var result = user.ReplaceRoles([]);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(AppUserErrors.RolesRequired);
        user.Roles.Count.ShouldBe(1);
    }

    [Fact]
    public void Disable_ThenEnable_RoundTrips()
    {
        var user = CreateUser().Value;

        user.Disable();
        user.Status.ShouldBe(AppUserStatus.Disabled);

        user.Enable();
        user.Status.ShouldBe(AppUserStatus.Active);
    }

    [Fact]
    public void Disable_IsIdempotent()
    {
        var user = CreateUser().Value;

        user.Disable().IsSuccess.ShouldBeTrue();
        user.Disable().IsSuccess.ShouldBeTrue();
        user.Status.ShouldBe(AppUserStatus.Disabled);
    }

    [Fact]
    public void UpdateProfile_WithBlankEmail_ClearsItRatherThanStoringWhitespace()
    {
        var user = CreateUser().Value;

        user.UpdateProfile("Dana Admin", "   ").IsSuccess.ShouldBeTrue();

        user.Email.ShouldBeNull();
    }

    [Fact]
    public void FromName_RejectsEveryNameTheSystemDoesNotDefine()
    {
        AppUserRole.FromName("Partner").IsFailure.ShouldBeTrue();
        AppUserRole.FromName(null).IsFailure.ShouldBeTrue();
        AppUserRole.FromName("").IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void FromName_AcceptsEveryKnownName()
    {
        foreach (var name in AppUserRole.KnownNames)
        {
            AppUserRole.FromName(name).IsSuccess.ShouldBeTrue($"{name} should be a known role");
        }
    }

    [Fact]
    public void Roles_WithTheSameName_CompareEqual()
    {
        // The role set relies on structural equality to deduplicate and to answer HasRole.
        AppUserRole.FromName("Finance").Value.ShouldBe(AppUserRole.FromName("finance").Value);
    }

    private static Result<AppUser> CreateUser(IReadOnlyList<string>? roles = null) =>
        AppUser.Create(
            Org,
            "auth0|1234567890",
            "Dana Admin",
            "dana@example.test",
            roles ?? ["OrgAdmin"]);
}
