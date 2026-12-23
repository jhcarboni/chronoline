using Microsoft.EntityFrameworkCore;

namespace Chronoline.Modules.Ingestion;

public sealed class IngestionDbContext(DbContextOptions<IngestionDbContext> options)
    : DbContext(options)
{
    public DbSet<EventRecord> Events => Set<EventRecord>();
    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("ingestion");

        modelBuilder.Entity<EventRecord>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Domain).HasMaxLength(200).IsRequired();
            e.Property(x => x.ExternalId).HasMaxLength(500).IsRequired();
            e.Property(x => x.EventType).HasMaxLength(200).IsRequired();
            e.Property(x => x.PayloadJson).HasColumnType("jsonb").IsRequired();
            e.Property(x => x.IdempotencyKey).HasMaxLength(500);
            e.HasIndex(x => x.IdempotencyKey).IsUnique()
                .HasFilter("\"IdempotencyKey\" IS NOT NULL");
            e.HasIndex(x => new { x.Domain, x.ExternalId, x.OccurredAt });
        });

        modelBuilder.Entity<OutboxMessage>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.DestinationSnapshotJson).HasColumnType("jsonb").IsRequired();
            e.Property(x => x.ClaimedBy).HasMaxLength(200);
            e.HasIndex(x => new { x.Status, x.NextAttemptAt });
            e.HasIndex(x => new { x.Status, x.ClaimedAt });
            e.HasIndex(x => new { x.Status, x.CompletedAt });
            e.HasIndex(x => new { x.Status, x.CreatedAt });
            e.HasIndex(x => x.EventId);
        });
    }
}
