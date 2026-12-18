using Shouldly;
using Ticketing.Domain.Organizations;

namespace Ticketing.UnitTests.Organizations;

/// <summary>
/// Rules for the control-plane provisioning factory (ADR 0002).
/// </summary>
[Trait("Category", "Unit")]
public sealed class OrganizationProvisioningTests
{
    [Fact]
    public void Provision_WithSuppliedId_UsesThatIdExactly()
    {
        // The whole point of Provision: the id must match the org_id the OIDC provider issues,
        // so it cannot be generated.
        var id = Guid.Parse("0194a1b2-c3d4-7000-8000-000000000001");

        var result = Organization.Provision(id, "Development Organization");

        result.IsSuccess.ShouldBeTrue();
        result.Value.Id.ShouldBe(id);
        result.Value.Name.ShouldBe("Development Organization");
        result.Value.Status.ShouldBe(OrganizationStatus.Active);
    }

    [Fact]
    public void Provision_WithEmptyId_ReturnsIdRequired()
    {
        var result = Organization.Provision(Guid.Empty, "Anything");

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(OrganizationErrors.IdRequired);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Provision_WithBlankName_ReturnsNameRequired(string? name)
    {
        var result = Organization.Provision(Guid.CreateVersion7(), name);

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(OrganizationErrors.NameRequired);
    }

    [Fact]
    public void Provision_WithOverlongName_ReturnsNameRequired()
    {
        var result = Organization.Provision(Guid.CreateVersion7(), new string('x', 201));

        result.IsFailure.ShouldBeTrue();
        result.Error.ShouldBe(OrganizationErrors.NameRequired);
    }

    [Fact]
    public void Provision_TrimsName()
    {
        var result = Organization.Provision(Guid.CreateVersion7(), "  Padded  ");

        result.IsSuccess.ShouldBeTrue();
        result.Value.Name.ShouldBe("Padded");
    }

    [Fact]
    public void Create_StillGeneratesItsOwnId()
    {
        // Provision must not have changed the ordinary factory's behaviour.
        var first = Organization.Create("Tenant");
        var second = Organization.Create("Tenant");

        first.IsSuccess.ShouldBeTrue();
        second.IsSuccess.ShouldBeTrue();
        first.Value.Id.ShouldNotBe(Guid.Empty);
        first.Value.Id.ShouldNotBe(second.Value.Id);
    }
}
