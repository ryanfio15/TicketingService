using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Idempotency;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class IdempotencyRecordConfiguration : IEntityTypeConfiguration<IdempotencyRecord>
{
    public void Configure(EntityTypeBuilder<IdempotencyRecord> builder)
    {
        builder.ToTable("IdempotencyRecords");
        TableShapes.SliceColumn(builder);

        // The database splits this table into 16 partitions, which this model cannot express. A
        // migration that rebuilds its clustered index has to keep them (ADR 0016).
        TableShapes.SequenceClustered(builder);

        builder.Property(r => r.OrganizationId).IsRequired();
        builder.Property(r => r.ClientId).IsRequired().HasMaxLength(200);
        builder.Property(r => r.Key).IsRequired().HasMaxLength(200);

        // SHA-256 hex of the request body.
        builder.Property(r => r.RequestHash).IsRequired().HasMaxLength(64);

        builder.Property(r => r.Status).IsRequired().HasConversion<int>();
        builder.Property(r => r.ResponseCode);

        // Compressed: these bodies were most of the database (ADR 0018). DECOMPRESS reads them in SQL.
        builder.Property(r => r.ResponseBody)
            .HasColumnType("varbinary(max)")
            .HasConversion(body => Gzip.Compress(body!), bytes => Gzip.Decompress(bytes));

        builder.Property(r => r.CreatedAt).IsRequired();

        // Unique on (ClientId, Key): the race between two concurrent retries of the same
        // request is resolved by the database rejecting the second insert, not by a
        // read-then-write in C# (spec section 13).
        builder.HasIndex(r => new { r.ClientId, r.Key })
            .IsUnique()
            .HasDatabaseName("UX_IdempotencyRecords_Client_Key")
            .UseDataCompression(DataCompressionType.Page);

        // Lets the purge find both kinds of old record without reading the table. Partitioned like the
        // table, which this model cannot express either.
        builder.HasIndex(r => new { r.Status, r.CreatedAt });
    }
}
