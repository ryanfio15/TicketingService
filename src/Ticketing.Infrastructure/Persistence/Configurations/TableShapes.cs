using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Common;

namespace Ticketing.Infrastructure.Persistence.Configurations;

/// <summary>
/// Shared mapping for the two table shapes defined by ADR 0001. Which shape an entity takes
/// depends on how write-heavy it is, not on anything in the domain.
/// </summary>
internal static class TableShapes
{
    /// <summary>
    /// Name of the shadow clustering key. It is a storage detail: never mapped to a domain
    /// property, never exposed in a DTO, never used as a foreign key.
    /// </summary>
    public const string SequenceColumn = "Sequence";

    /// <summary>
    /// Low-volume configuration tables: an ordinary clustered GUID primary key. Page splits
    /// across a few thousand rows are not worth an extra column.
    /// </summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="builder">The entity builder.</param>
    public static void ClusteredGuidKey<TEntity>(EntityTypeBuilder<TEntity> builder)
        where TEntity : Entity
    {
        builder.HasKey(e => e.Id).IsClustered();
        builder.Property(e => e.Id).ValueGeneratedNever();
    }

    /// <summary>
    /// High-volume, insert-heavy tables: the GUID primary key is nonclustered, and a
    /// <c>BIGINT IDENTITY</c> shadow column carries the clustered index.
    /// </summary>
    /// <remarks>
    /// GUIDv7 is not sequential under SQL Server's <c>uniqueidentifier</c> ordering, which
    /// compares the last six bytes first while v7 puts its timestamp in the first six. A
    /// clustered GUID key here would split pages on every insert. See ADR 0001.
    /// </remarks>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="builder">The entity builder.</param>
    public static void SequenceClustered<TEntity>(EntityTypeBuilder<TEntity> builder)
        where TEntity : Entity
    {
        builder.HasKey(e => e.Id).IsClustered(false);
        builder.Property(e => e.Id).ValueGeneratedNever();

        builder.Property<long>(SequenceColumn).ValueGeneratedOnAdd();
        builder.HasIndex(SequenceColumn).IsUnique().IsClustered();
    }

    /// <summary>
    /// Maps the optimistic concurrency token to SQL Server's <c>rowversion</c>. Surfaced to
    /// clients as an <c>ETag</c> and required back in <c>If-Match</c> on admin edits.
    /// </summary>
    /// <typeparam name="TEntity">The aggregate type.</typeparam>
    /// <param name="builder">The entity builder.</param>
    public static void RowVersion<TEntity>(EntityTypeBuilder<TEntity> builder)
        where TEntity : AggregateRoot
    {
        builder.Property(e => e.RowVersion).IsRowVersion();
    }
}
