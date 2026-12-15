namespace Ticketing.UnitTests;

/// <summary>
/// Proves the test harness itself works. Real domain tests arrive in M1 step 3.
/// </summary>
public sealed class SolutionSkeletonTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void UnitTestProject_References_DomainAndApplication()
    {
        // The dependency rule is enforced by the ProjectReference graph, so the fact that
        // these assemblies resolve at all is the assertion.
        typeof(Domain.AssemblyMarker).Assembly.GetName().Name.ShouldBe("Ticketing.Domain");
        typeof(Application.AssemblyMarker).Assembly.GetName().Name.ShouldBe("Ticketing.Application");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Domain_ReferencesNoInfrastructure()
    {
        // CLAUDE.md: "Domain never references EF Core, ASP.NET, or any NuGet package."
        var referenced = typeof(Domain.AssemblyMarker).Assembly
            .GetReferencedAssemblies()
            .Select(a => a.Name!)
            .ToArray();

        referenced.ShouldNotContain(name => name.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal));
        referenced.ShouldNotContain(name => name.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal));
        referenced.ShouldNotContain("Dapper");
        referenced.ShouldNotContain("Ticketing.Application");
        referenced.ShouldNotContain("Ticketing.Infrastructure");
    }
}
