namespace Ticketing.Infrastructure.Sharding;

/// <summary>How the controller starts a SQL Server on Kubernetes for each shard (ADR 0027).</summary>
public sealed class KubernetesOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "ShardPool:Kubernetes";

    /// <summary>
    /// The folder with <c>service.yaml</c> and <c>statefulset.yaml</c>, in which
    /// <see cref="ShardPoolOptions.NamePlaceholder"/> stands for the shard's name. Without it, shards are databases in
    /// one SQL Server.
    /// </summary>
    public string? Manifests { get; set; }

    /// <summary>Address of the Kubernetes API.</summary>
    public Uri Address { get; set; } = new("https://kubernetes.default.svc");

    /// <summary>The folder Kubernetes puts the pod's own token, certificate and namespace in.</summary>
    public string ServiceAccount { get; set; } = "/var/run/secrets/kubernetes.io/serviceaccount";
}
