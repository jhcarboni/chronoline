using Microsoft.EntityFrameworkCore;

namespace Chronoline.Modules.Configuration;

public sealed class ConfigurationDbContext(DbContextOptions<ConfigurationDbContext> options)
    : DbContext(options)
{
    public DbSet<EventType> EventTypes => Set<EventType>();
    public DbSet<Destination> Destinations => Set<Destination>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("configuration");

        modelBuilder.Entity<EventType>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Domain).HasMaxLength(200).IsRequired();
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.HasIndex(x => new { x.Domain, x.Name }).IsUnique();
            e.HasMany(x => x.Destinations)
                .WithOne(x => x.EventType)
                .HasForeignKey(x => x.EventTypeId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Destination>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(200).IsRequired();
            e.Property(x => x.HeadersJson).HasColumnType("jsonb");
        });
    }
}
