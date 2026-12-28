using Dapper;
using Microsoft.Data.SqlClient;
using Shouldly;
using Ticketing.IntegrationTests.Infrastructure;
using Xunit;

namespace Ticketing.IntegrationTests.Api;

/// <summary>A new instance opens its connections before it takes requests.</summary>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class WarmUpTests(DatabaseFixture fixture)
{
    [Fact]
    public async Task Start_WithWarmUpConfigured_OpensThatManyConnectionsFirst()
    {
        var program = $"warm-{Guid.NewGuid():N}";

        await using var factory = new TicketingApiFactory();
        factory.ConfigurationOverrides["WarmUp:ConnectionsPerShard"] = "7";
        factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] =
            new SqlConnectionStringBuilder(fixture.ConnectionString) { ApplicationName = program }
                .ConnectionString;

        factory.StartHost();

        await using var connection = new SqlConnection(fixture.ConnectionString);
        var open = await connection.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.dm_exec_sessions WHERE program_name = @program;",
            new { program });

        open.ShouldBeGreaterThanOrEqualTo(7);
    }

    [Fact]
    public async Task Start_WhenTheDatabaseIsDown_StillStarts()
    {
        await using var factory = new TicketingApiFactory();
        factory.ConfigurationOverrides["WarmUp:ConnectionsPerShard"] = "1";
        factory.ConfigurationOverrides["WarmUp:TimeoutSeconds"] = "2";
        factory.ConfigurationOverrides["ConnectionStrings:Ticketing"] =
            "Server=127.0.0.1,1;Database=None;User Id=none;Password=none;Connect Timeout=1";

        factory.StartHost();

        using var client = factory.CreateClient();
        using var response = await client.GetAsync(
            new Uri("/health/live", UriKind.Relative), TestContext.Current.CancellationToken);

        response.IsSuccessStatusCode.ShouldBeTrue();
    }
}
