using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>Every shard has a SQL Server of its own on Kubernetes (ADR 0027).</summary>
/// <param name="client">Reaches the Kubernetes API.</param>
/// <param name="databases">Works on the database once its server runs.</param>
/// <param name="options">Where the manifests are.</param>
/// <remarks>
/// It asks for a StatefulSet and leaves the rest to Kubernetes. If no machine is free, the pod waits for one, and so
/// does the shard.
/// </remarks>
internal sealed class KubernetesSqlServers(
    HttpClient client,
    SharedSqlServer databases,
    IOptions<KubernetesOptions> options) : IShardServers
{
    // Changed fields that Kubernetes fills in itself are left alone: this is a server-side apply.
    private const string Apply = "?fieldManager=ticketing-controller&force=true";

    /// <inheritdoc />
    public async Task<bool> CreateAsync(Shard shard, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(shard);

        await ApplyAsync("service.yaml", Service(shard), shard, cancellationToken).ConfigureAwait(false);
        await ApplyAsync("statefulset.yaml", StatefulSet(shard), shard, cancellationToken).ConfigureAwait(false);

        return await AnswersAsync(shard, cancellationToken).ConfigureAwait(false)
            && await databases.CreateAsync(shard, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<string> BackUpAsync(
        Shard shard,
        IReadOnlyList<string> tables,
        CancellationToken cancellationToken) =>
        databases.BackUpAsync(shard, tables, cancellationToken);

    /// <inheritdoc />
    public async Task RemoveAsync(Shard shard, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(shard);

        await DeleteAsync(StatefulSet(shard), cancellationToken).ConfigureAwait(false);
        await DeleteAsync(Service(shard), cancellationToken).ConfigureAwait(false);

        // Kubernetes keeps the disks of a StatefulSet. The one with the backup stays.
        await DeleteAsync(Core($"persistentvolumeclaims/data-{Server(shard)}-0"), cancellationToken)
            .ConfigureAwait(false);
    }

    private static string Server(Shard shard) => $"sql-{shard.Name}";

    private string Service(Shard shard) => Core($"services/{Server(shard)}");

    private string StatefulSet(Shard shard) =>
        $"apis/apps/v1/namespaces/{Namespace()}/statefulsets/{Server(shard)}";

    private string Core(string resource) => $"api/v1/namespaces/{Namespace()}/{resource}";

    private string Namespace() => File.ReadAllText(Path.Combine(options.Value.ServiceAccount, "namespace")).Trim();

    private async Task ApplyAsync(string file, string path, Shard shard, CancellationToken cancellationToken)
    {
        var manifest = (await File
            .ReadAllTextAsync(Path.Combine(options.Value.Manifests!, file), cancellationToken)
            .ConfigureAwait(false))
            .Replace(ShardPoolOptions.NamePlaceholder, shard.Name, StringComparison.Ordinal);

        using var content = new StringContent(manifest, Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/apply-patch+yaml");
        using var response = await SendAsync(HttpMethod.Patch, path + Apply, content, cancellationToken)
            .ConfigureAwait(false);
        await RequireSuccessAsync(response, path, cancellationToken).ConfigureAwait(false);
    }

    private async Task DeleteAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Delete, path, content: null, cancellationToken)
            .ConfigureAwait(false);

        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            await RequireSuccessAsync(response, path, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string path,
        HttpContent? content,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(options.Value.Address, path))
        {
            Content = content,
        };

        // Read every time: Kubernetes replaces it every hour.
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            (await File.ReadAllTextAsync(
                Path.Combine(options.Value.ServiceAccount, "token"), cancellationToken).ConfigureAwait(false)).Trim());

        return await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private static async Task RequireSuccessAsync(
        HttpResponseMessage response,
        string path,
        CancellationToken cancellationToken)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Kubernetes answered {(int)response.StatusCode} for {path}: "
                + await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        }
    }

    private static async Task<bool> AnswersAsync(Shard shard, CancellationToken cancellationToken)
    {
        // The database does not exist yet the first time.
        var address = new SqlConnectionStringBuilder(shard.ConnectionString)
        {
            InitialCatalog = "master",
            ConnectTimeout = 5,
            Pooling = false,
        };
        await using var connection = new SqlConnection(address.ConnectionString);

        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            return true;
        }
        catch (SqlException)
        {
            // Still starting, or waiting for a free machine. The next pass asks again.
            return false;
        }
    }
}
