using Chronoline.Modules.Configuration;
using Microsoft.EntityFrameworkCore;

namespace Chronoline.Modules.Dispatch;

public sealed class DispatchAttempt
{
    public Guid Id { get; set; }
    public Guid OutboxMessageId { get; set; }
    public Guid EventId { get; set; }
    public string DestinationName { get; set; } = string.Empty;
    public DestinationKind Kind { get; set; }
    public int AttemptNumber { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public long DurationMs { get; set; }
    public bool Success { get; set; }
    public int? StatusCode { get; set; }
    public string? ResponseBody { get; set; }
    public string? Error { get; set; }
}

public sealed class DispatchDbContext(DbContextOptions<DispatchDbContext> options)
    : DbContext(options)
{
    public DbSet<DispatchAttempt> Attempts => Set<DispatchAttempt>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("dispatch");

        modelBuilder.Entity<DispatchAttempt>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.DestinationName).HasMaxLength(200).IsRequired();
            e.HasIndex(x => x.EventId);
            e.HasIndex(x => x.OutboxMessageId);
            e.HasIndex(x => x.StartedAt)
                .IsDescending()
                .HasFilter("\"Success\" = false");
        });
    }
}
