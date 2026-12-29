namespace Ticketing.Api.Sharding;

/// <summary>
/// Says how an endpoint finds the database it needs (docs/design/phase2-scale-out.md section 4).
/// </summary>
/// <param name="source">Where the answer comes from.</param>
/// <param name="path">
/// For <see cref="DataSource.RouteId"/>, the route parameter holding the id. For
/// <see cref="DataSource.BodyId"/>, the names leading to it in the JSON body, separated by dots; the
/// first entry of a list is used.
/// </param>
/// <remarks>
/// Every endpoint carries one, on the action or its controller, and a test fails if one does not. An
/// endpoint that forgot would look in the control database and report other shards' data as missing.
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class DataOnAttribute(DataSource source, string? path = null) : Attribute
{
    /// <summary>Where the answer comes from.</summary>
    public DataSource Source { get; } = source;

    /// <summary>The route parameter or body path holding the id.</summary>
    public string? Path { get; } = path;
}

/// <summary>How an endpoint finds its database.</summary>
public enum DataSource
{
    /// <summary>Always the control database, or no database.</summary>
    Control,

    /// <summary>The shard holding an id in the URL.</summary>
    RouteId,

    /// <summary>The shard holding an id in the JSON body.</summary>
    BodyId,

    /// <summary>The application service works it out, because it takes more than reading an id.</summary>
    Service,

    /// <summary>All of them: a list that spans events.</summary>
    EveryShard,

    /// <summary>The reporting database, a few seconds behind (ADR 0021).</summary>
    Reporting,
}
