using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ticketing.Domain.Sharding;

namespace Ticketing.Infrastructure.Persistence.Configurations;

internal sealed class ShardTaskConfiguration : IEntityTypeConfiguration<ShardTask>
{
    public void Configure(EntityTypeBuilder<ShardTask> builder)
    {
        builder.ToTable("ShardTasks");
        TableShapes.SequenceClustered(builder);

        builder.Property(t => t.OrganizationId).IsRequired();
        builder.Property(t => t.OrderId).IsRequired();
        builder.Property(t => t.TargetId).IsRequired();
        builder.Property(t => t.Kind).IsRequired().HasConversion<string>().HasMaxLength(32);
        builder.Property(t => t.Payload).IsRequired().HasColumnType("nvarchar(max)");
        builder.Property(t => t.CreatedAt).IsRequired();
        builder.Property(t => t.NextAttemptAt).IsRequired();
        builder.Property(t => t.AttemptCount).IsRequired();
        builder.Property(t => t.LastError).HasMaxLength(ShardTask.MaxErrorLength);
        builder.Property(t => t.Outcome).HasConversion<string>().HasMaxLength(32);
        builder.Property(t => t.CompletedAt);

        builder.HasIndex(t => t.OrderId);

        // The worker looks every two seconds, so the index holds only what is waiting.
        builder.HasIndex(t => t.NextAttemptAt, "IX_ShardTasks_Waiting")
            .IncludeProperties(t => t.OrderId)
            .HasFilter("[CompletedAt] IS NULL");
    }
}

internal sealed class ShardTaskReceiptConfiguration : IEntityTypeConfiguration<ShardTaskReceipt>
{
    public void Configure(EntityTypeBuilder<ShardTaskReceipt> builder)
    {
        builder.ToTable("ShardTaskReceipts");
        TableShapes.SliceColumn(builder);
        TableShapes.SequenceClustered(builder);

        builder.Property(r => r.OrganizationId).IsRequired();
        builder.Property(r => r.OrderId).IsRequired();
        builder.Property(r => r.Kind).IsRequired().HasConversion<string>().HasMaxLength(32);
        builder.Property(r => r.Outcome).IsRequired().HasConversion<string>().HasMaxLength(32);
        builder.Property(r => r.Payload).IsRequired().HasColumnType("nvarchar(max)");
        builder.Property(r => r.At).IsRequired();

        builder.HasIndex(r => r.OrderId);
    }
}
