using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Ticketing.Domain.Idempotency;
using Ticketing.Domain.Messaging;

namespace Ticketing.Infrastructure.Sharding;

/// <summary>A table whose rows move with their slice.</summary>
/// <param name="Table">Its name and columns.</param>
/// <param name="SliceOf">SQL for the slice of a row <c>t</c>.</param>
/// <param name="Check">How the two copies are compared before the switch.</param>
/// <param name="Unique">
/// Columns that may already be taken on the target by a row of another slice, which then stays.
/// </param>
internal sealed record SliceTable(
    CopiedTable Table,
    string SliceOf,
    SliceCheck Check,
    IReadOnlyList<string> Unique)
{
    /// <summary>
    /// Whether change tracking lists what changed. Every request writes idempotency records several times, and
    /// the list of changes puts them all on one page: orders took ten seconds instead of a tenth of one.
    /// </summary>
    public bool IsTracked => Table.Name != Untracked;

    private const string Untracked = "IdempotencyRecords";

    /// <summary>Lists every table that moves, owners before the rows that belong to them.</summary>
    /// <param name="model">The EF Core model.</param>
    /// <returns>The tables.</returns>
    public static IReadOnlyList<SliceTable> ListAll(IModel model)
    {
        ArgumentNullException.ThrowIfNull(model);

        var owners = SliceMap.ById
            .OrderBy(type => type.Name, StringComparer.Ordinal)
            .Select(type => new SliceTable(
                CopiedTable.For(model, type), "dbo.SliceOf(t.[Id])", SliceCheck.Everything, []));

        var owned = model.GetEntityTypes()
            .Where(entity => entity.FindOwnership() is { } owner
                && SliceMap.ById.Contains(owner.PrincipalEntityType.ClrType))
            .OrderBy(entity => entity.ClrType.Name, StringComparer.Ordinal)
            .Select(entity => new SliceTable(
                CopiedTable.For(model, entity.ClrType),
                $"dbo.SliceOf(t.[{entity.FindOwnership()!.Properties[0].GetColumnName()}])",
                SliceCheck.Everything,
                []));

        var marked = SliceMap.ByColumn
            .OrderBy(type => type.Name, StringComparer.Ordinal)
            .Select(type => new SliceTable(
                CopiedTable.For(model, type),
                $"t.[{SliceMap.Column}]",
                Unverified.Contains(type) ? SliceCheck.Nothing : SliceCheck.Count,
                Unverified.Contains(type) ? FindUnique(model, type) : []));

        return [.. owners, .. owned, .. marked];
    }

    // The clean-up deletes old ones whenever it likes, and a client can use one key on two shards.
    private static readonly HashSet<Type> Unverified = [typeof(IdempotencyRecord), typeof(InboxMessage)];

    private static string[] FindUnique(IModel model, Type type) =>
        [.. model.FindEntityType(type)!.GetIndexes()
            .Single(index => index.IsUnique && index.Properties[0].Name != "Sequence")
            .Properties.Select(property => property.GetColumnName())];
}
