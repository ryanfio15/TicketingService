using System.Net;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Ticketing.Infrastructure.Sharding;
using Ticketing.IntegrationTests.Infrastructure;

namespace Ticketing.IntegrationTests.Sharding;

/// <summary>What Ticketing.ShardOps asks of Kubernetes (ADR 0027). The real thing is tried on a cluster.</summary>
[Collection(DatabaseCollection.Name)]
[Trait("Category", "Integration")]
public sealed class KubernetesSqlServersTests(DatabaseFixture fixture) : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory().FullName;

    private readonly Cluster _cluster = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _cluster.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task Create_WhenTheServerAnswers_AppliesBothManifestsAndCreatesTheDatabase()
    {
        var shard = Shard("kube1", fixture.ConnectionString, "Ticketing_kube1");

        (await Servers().CreateAsync(shard, Token)).ShouldBeTrue();

        _cluster.Requests.ShouldBe(
        [
            "PATCH /api/v1/namespaces/tickets/services/sql-kube1?fieldManager=ticketing-shardops&force=true",
            "PATCH /apis/apps/v1/namespaces/tickets/statefulsets/sql-kube1?fieldManager=ticketing-shardops&force=true",
        ]);
        _cluster.Bodies.ShouldBe(["name: sql-kube1", "set: sql-kube1"]);
        _cluster.Tokens.ShouldAllBe(token => token == "Bearer the-token");
        await using var connection = new SqlConnection(shard.ConnectionString);
        (await connection.ExecuteScalarAsync<string>("SELECT DB_NAME();")).ShouldBe("Ticketing_kube1");
    }

    [Fact]
    public async Task Create_WhileTheServerStarts_SaysNotYet() =>
        (await Servers().CreateAsync(Shard("kube2", "Server=127.0.0.1,1;User Id=x;Password=x", "Ticketing"), Token))
            .ShouldBeFalse();

    [Fact]
    public async Task Create_WhenKubernetesRefuses_Fails()
    {
        _cluster.Answer = HttpStatusCode.Forbidden;

        (await Should.ThrowAsync<InvalidOperationException>(
            () => Servers().CreateAsync(Shard("kube3", fixture.ConnectionString, "Ticketing"), Token)))
            .Message.ShouldContain("403");
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Remove_EvenWhenAlreadyHalfDone_DeletesAllButTheBackup(HttpStatusCode answer)
    {
        _cluster.Answer = answer;

        await Servers().RemoveAsync(Shard("kube4", fixture.ConnectionString, "Ticketing"), Token);

        _cluster.Requests.ShouldBe(
        [
            "DELETE /apis/apps/v1/namespaces/tickets/statefulsets/sql-kube4",
            "DELETE /api/v1/namespaces/tickets/services/sql-kube4",
            "DELETE /api/v1/namespaces/tickets/persistentvolumeclaims/data-sql-kube4-0",
        ]);
    }

    private KubernetesSqlServers Servers()
    {
        File.WriteAllText(Path.Combine(_folder, "service.yaml"), "name: sql-{name}");
        File.WriteAllText(Path.Combine(_folder, "statefulset.yaml"), "set: sql-{name}");
        File.WriteAllText(Path.Combine(_folder, "namespace"), "tickets\n");
        File.WriteAllText(Path.Combine(_folder, "token"), "the-token\n");

        return new KubernetesSqlServers(
            new HttpClient(_cluster, disposeHandler: false),
            new SharedSqlServer(Options.Create(new ShardPoolOptions()), TimeProvider.System),
            Options.Create(new KubernetesOptions
            {
                Manifests = _folder,
                ServiceAccount = _folder,
                Address = new Uri("https://cluster.test"),
            }));
    }

    private static Shard Shard(string name, string address, string database) =>
        new(name, new SqlConnectionStringBuilder(address) { InitialCatalog = database }.ConnectionString);

    private sealed class Cluster : HttpMessageHandler
    {
        public HttpStatusCode Answer { get; set; } = HttpStatusCode.OK;

        public List<string> Requests { get; } = [];

        public List<string> Bodies { get; } = [];

        public List<string> Tokens { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.PathAndQuery}");
            Tokens.Add(request.Headers.Authorization!.ToString());

            if (request.Content is not null)
            {
                request.Content.Headers.ContentType!.ToString().ShouldBe("application/apply-patch+yaml");
                Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            }

            return new HttpResponseMessage(Answer);
        }
    }
}
