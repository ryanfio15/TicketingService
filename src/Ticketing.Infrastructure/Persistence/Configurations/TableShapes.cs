using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Common;
using Ticketing.Infrastructure.Sharding;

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
    /// The same shape as <see cref="SequenceClustered{TEntity}"/>, for rows that belong to another
    /// entity, such as order lines.
    /// </summary>
    /// <typeparam name="TOwner">The owning entity type.</typeparam>
    /// <typeparam name="TEntity">The owned entity type.</typeparam>
    /// <param name="builder">The owned entity builder.</param>
    public static void SequenceClustered<TOwner, TEntity>(
        OwnedNavigationBuilder<TOwner, TEntity> builder)
        where TOwner : class
        where TEntity : class
    {
        builder.HasKey(nameof(Entity.Id)).IsClustered(false);

        // The id is assigned in the domain, like every other key here. Without this EF treats a Guid
        // key as store-generated and plans the write accordingly.
        builder.Property<Guid>(nameof(Entity.Id)).ValueGeneratedNever();

        builder.Property<long>(SequenceColumn).ValueGeneratedOnAdd();
        builder.HasIndex(SequenceColumn).IsUnique().IsClustered();
    }

    /// <summary>Adds the column naming the slice of a row whose id does not (ADR 0023).</summary>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <param name="builder">The entity builder.</param>
    public static void SliceColumn<TEntity>(EntityTypeBuilder<TEntity> builder)
        where TEntity : Entity =>
        builder.Property<int>(SliceMap.Column).HasDefaultValue(RoutedId.First);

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
