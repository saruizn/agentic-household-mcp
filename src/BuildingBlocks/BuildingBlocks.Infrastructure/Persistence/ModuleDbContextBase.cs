using Microsoft.EntityFrameworkCore;

namespace BuildingBlocks.Infrastructure.Persistence;

public abstract class ModuleDbContextBase(DbContextOptions options) : DbContext(options)
{
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public DbSet<InboxMessage> InboxMessages => Set<InboxMessage>();
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();

    protected static void ConfigureBuildingBlocksEntities(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.Entity<OutboxMessage>(entity =>
        {
            entity.ToTable("outbox_messages");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.EventType).HasMaxLength(256).IsRequired();
            entity.Property(x => x.RoutingKey).HasMaxLength(256).IsRequired();
            entity.Property(x => x.PayloadJson).HasColumnType("jsonb").IsRequired();
            entity.Property(x => x.TraceParent).HasMaxLength(128);
            entity.Property(x => x.LastError).HasMaxLength(2000);
            entity.HasIndex(x => x.ProcessedAtUtc);
            entity.HasIndex(x => x.OccurredAtUtc);
        });

        modelBuilder.Entity<InboxMessage>(entity =>
        {
            entity.ToTable("inbox_messages");
            entity.HasKey(x => new { x.EventId, x.ConsumerName });
            entity.Property(x => x.EventType).HasMaxLength(256).IsRequired();
            entity.Property(x => x.ConsumerName).HasMaxLength(128).IsRequired();
        });

        modelBuilder.Entity<IdempotencyRecord>(entity =>
        {
            entity.ToTable("idempotency_records");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.RequestName).HasMaxLength(256).IsRequired();
            entity.Property(x => x.ActorUserId).HasMaxLength(256).IsRequired();
            entity.Property(x => x.ResponseJson).HasColumnType("jsonb").IsRequired();
            entity.HasIndex(x => new { x.ActorUserId, x.IdempotencyKey, x.RequestName }).IsUnique();
        });
    }
}
