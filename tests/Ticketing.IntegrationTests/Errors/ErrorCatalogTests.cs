using System.Reflection;
using Ticketing.Api.Errors;
using Ticketing.Domain.Common;
using AssemblyMarker = Ticketing.Domain.AssemblyMarker;

namespace Ticketing.IntegrationTests.Errors;

// Lives in the integration project because it reflects over the Api assembly, which
// CLAUDE.md keeps out of Ticketing.UnitTests. It performs no I/O and needs no containers.
[Trait("Category", "Integration")]
public sealed class ErrorCatalogTests
{
    /// <summary>
    /// Every <c>public static readonly Error</c> declared anywhere in the domain assembly.
    /// </summary>
    public static TheoryData<string, string> AllDomainErrors()
    {
        var data = new TheoryData<string, string>();

        foreach (var error in DiscoverDomainErrors())
        {
            data.Add(error.DeclaringType, error.Error.Code);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AllDomainErrors))]
    public void EveryDomainError_HasAnExplicitStatusMapping(string declaringType, string code)
    {
        // This is the guard that makes the catalog trustworthy. Adding an error to the domain
        // without deciding its status code fails the build rather than silently returning 500
        // to a client who did nothing wrong.
        ErrorCatalog.IsMapped(code).ShouldBeTrue(
            $"{declaringType}.{code} has no mapping in ErrorCatalog. "
            + "Add one, choosing the status deliberately: 409 for a state conflict, "
            + "422 for a validation failure, 404 for something the caller may not see.");
    }

    [Fact]
    public void Catalog_HasNoMappingsForErrorsThatNoLongerExist()
    {
        // The other direction: a renamed or deleted error leaves a dead mapping behind, and
        // dead entries make the catalog look more complete than it is.
        var domainCodes = DiscoverDomainErrors()
            .Select(e => e.Error.Code)
            .ToHashSet(StringComparer.Ordinal);

        var orphans = ErrorCatalog.MappedCodes
            .Where(code => !domainCodes.Contains(code))
            .ToArray();

        orphans.ShouldBeEmpty();
    }

    [Fact]
    public void ToStatusCode_UnmappedCode_ReturnsServerErrorNotClientError()
    {
        // An unmapped code is this catalog's bug. Reporting it as a 4xx would blame the
        // caller and hide the defect from error-rate alerting.
        var status = ErrorCatalog.ToStatusCode(new Error("NOT_A_REAL_CODE", "x"));

        ((int)status).ShouldBe(500);
    }

    [Fact]
    public void ErrorCodes_AreUniqueAcrossTheDomain()
    {
        // Codes are part of the public contract, so two errors sharing one code would make
        // the contract ambiguous and the mapping arbitrary.
        var duplicates = DiscoverDomainErrors()
            .GroupBy(e => e.Error.Code, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToArray();

        duplicates.ShouldBeEmpty();
    }

    [Fact]
    public void ErrorCodes_AreScreamingSnakeCase()
    {
        var malformed = DiscoverDomainErrors()
            .Select(e => e.Error.Code)
            .Where(code => !code.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c == '_'))
            .ToArray();

        malformed.ShouldBeEmpty();
    }

    private static List<(string DeclaringType, Error Error)> DiscoverDomainErrors() =>
        typeof(AssemblyMarker).Assembly
            .GetTypes()
            .SelectMany(type => type.GetFields(BindingFlags.Public | BindingFlags.Static))
            .Where(field => field.IsInitOnly && field.FieldType == typeof(Error))
            .Select(field => (
                DeclaringType: field.DeclaringType!.Name,
                Error: (Error)field.GetValue(null)!))
            // Error.None is the absence of an error and never reaches an HTTP response.
            .Where(entry => entry.Error.Code.Length > 0)
            .ToList();
}
