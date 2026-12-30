using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>A table whose rows are copied from one database to another.</summary>
/// <param name="Name">The table's name.</param>
/// <param name="Columns">The columns to copy: all but those SQL Server fills in by itself.</param>
/// <param name="Key">The primary key's columns.</param>
internal sealed record CopiedTable(
    string Name,
    IReadOnlyList<string> Columns,
    IReadOnlyList<string> Key)
{
    /// <summary>Reads a table's shape from the EF Core model.</summary>
    /// <param name="model">The model.</param>
    /// <param name="type">The entity stored in the table.</param>
    /// <returns>The table.</returns>
    public static CopiedTable For(IModel model, Type type)
    {
        var entity = model.GetEntityTypes().Single(candidate => candidate.ClrType == type);
        var table = StoreObjectIdentifier.Create(entity, StoreObjectType.Table)
            ?? throw new InvalidOperationException($"{type.Name} is not mapped to a table.");

        return new CopiedTable(
            table.Name,
            [.. entity.GetProperties()
                .Where(property => property.ValueGenerated == ValueGenerated.Never
                    || property.IsKey()
                    || property.Name == SliceMap.Column)
                .Select(property => property.GetColumnName(table)!)],
            [.. entity.FindPrimaryKey()!.Properties.Select(property => property.GetColumnName(table)!)]);
    }

    /// <summary>Writes columns as a SQL list.</summary>
    /// <param name="columns">The columns.</param>
    /// <param name="alias">The table alias to put in front of each, if any.</param>
    /// <returns>The list.</returns>
    public static string List(IEnumerable<string> columns, string? alias = null) =>
        string.Join(", ", columns.Select(column =>
            alias is null ? $"[{column}]" : $"{alias}.[{column}]"));
}
