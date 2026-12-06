using AsyncMonolith.Consumers;
using AsyncMonolith.Scheduling;
using AsyncMonolith.Utilities;
using Example.Api.Orders;
using Example.Api.Spam;
using Microsoft.EntityFrameworkCore;

namespace Example.Api;

public class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : DbContext(options)
{
    public DbSet<SubmittedValue> SubmittedValues { get; set; } = default!;
    public DbSet<Order> Orders { get; set; } = default!;
    public DbSet<SentEmail> SentEmails { get; set; } = default!;
    public DbSet<ConsumerMessage> ConsumerMessages { get; set; } = default!;
    public DbSet<PoisonedMessage> PoisonedMessages { get; set; } = default!;
    public DbSet<ScheduledMessage> ScheduledMessages { get; set; } = default!;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ConfigureAsyncMonolith();

        modelBuilder.Entity<Order>(order =>
        {
            order.ToTable("orders");
            order.Property(o => o.Total).HasPrecision(18, 2);
            order.Property(o => o.Status).HasConversion<string>().HasMaxLength(32);
            order.HasMany(o => o.Lines).WithOne().HasForeignKey(l => l.OrderId);
        });
        modelBuilder.Entity<OrderLine>(line =>
        {
            line.ToTable("order_lines");
            line.Property(l => l.UnitPrice).HasPrecision(18, 2);
        });
        modelBuilder.Entity<SentEmail>(email =>
        {
            email.ToTable("sent_emails");
            email.HasKey(e => e.Key);
        });

        base.OnModelCreating(modelBuilder);
    }
}