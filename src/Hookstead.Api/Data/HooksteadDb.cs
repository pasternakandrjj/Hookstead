using Microsoft.EntityFrameworkCore;

namespace Hookstead.Api.Data;

public sealed class HooksteadDb(DbContextOptions<HooksteadDb> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<InboxEvent> InboxEvents => Set<InboxEvent>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Order>(e =>
        {
            e.Property(x => x.Currency).HasMaxLength(3);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.PaymentIntentId).HasMaxLength(255);
            e.Property(x => x.FailureReason).HasMaxLength(500);
            e.HasIndex(x => x.PaymentIntentId).IsUnique();
            // Optimistic concurrency on PostgreSQL's row version.
            e.Property<uint>("RowVersion").IsRowVersion();
        });

        b.Entity<InboxEvent>(e =>
        {
            e.Property(x => x.Id).HasMaxLength(255);
            e.Property(x => x.Type).HasMaxLength(100);
            e.Property(x => x.Payload).HasColumnType("jsonb");
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.LastError).HasMaxLength(2000);
            e.HasIndex(x => new { x.Status, x.NextAttemptAt });
        });

        b.Entity<OutboxMessage>(e =>
        {
            e.Property(x => x.Type).HasMaxLength(100);
            e.Property(x => x.Payload).HasColumnType("jsonb");
            e.Property(x => x.LastError).HasMaxLength(2000);
            e.HasIndex(x => x.MessageId).IsUnique();
            e.HasIndex(x => new { x.SentAt, x.DeadLettered, x.NextAttemptAt });
        });
    }
}
