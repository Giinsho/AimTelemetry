using Microsoft.EntityFrameworkCore;

namespace AimTelemetry.Api.Data;

public sealed class AimTelemetryDbContext(DbContextOptions<AimTelemetryDbContext> options) : DbContext(options)
{
    public DbSet<UserEntity> Users => Set<UserEntity>();
    public DbSet<TeamEntity> Teams => Set<TeamEntity>();
    public DbSet<TeamMemberEntity> TeamMembers => Set<TeamMemberEntity>();
    public DbSet<SyncedSessionEntity> SyncedSessions => Set<SyncedSessionEntity>();
    public DbSet<SubscriptionEntity> Subscriptions => Set<SubscriptionEntity>();
    public DbSet<AuditLogEntity> AuditLogs => Set<AuditLogEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<UserEntity>(e =>
        {
            e.ToTable("users");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Email).IsUnique();
            e.Property(x => x.Email).HasMaxLength(256).IsRequired();
            e.Property(x => x.DisplayName).HasMaxLength(128).IsRequired();
        });

        modelBuilder.Entity<TeamEntity>(e =>
        {
            e.ToTable("teams");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(128).IsRequired();
        });

        modelBuilder.Entity<TeamMemberEntity>(e =>
        {
            e.ToTable("team_members");
            e.HasKey(x => new { x.TeamId, x.UserId });
            e.Property(x => x.Role).HasConversion<string>().HasMaxLength(32);
            e.HasOne(x => x.Team).WithMany(t => t.Members).HasForeignKey(x => x.TeamId);
            e.HasOne(x => x.User).WithMany(u => u.TeamMemberships).HasForeignKey(x => x.UserId);
        });

        modelBuilder.Entity<SyncedSessionEntity>(e =>
        {
            e.ToTable("synced_sessions");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.UserId);
            e.HasIndex(x => x.TeamId);
            e.Property(x => x.AppName).HasMaxLength(128).IsRequired();
            e.Property(x => x.MetricsJson).HasColumnType("jsonb").IsRequired();
            e.Property(x => x.HeatmapBlob).HasColumnType("bytea").IsRequired();
            e.Property(x => x.PayloadSignature).HasColumnType("text").IsRequired();
            e.HasOne(x => x.User).WithMany(u => u.SyncedSessions).HasForeignKey(x => x.UserId);
        });

        modelBuilder.Entity<SubscriptionEntity>(e =>
        {
            e.ToTable("subscriptions");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.UserId).IsUnique();
            e.Property(x => x.PlanTier).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Status).HasMaxLength(32);
            e.HasOne(x => x.User).WithOne(u => u.Subscription).HasForeignKey<SubscriptionEntity>(x => x.UserId);
        });

        modelBuilder.Entity<AuditLogEntity>(e =>
        {
            e.ToTable("audit_logs");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.CreatedAt);
            e.Property(x => x.Action).HasMaxLength(128).IsRequired();
            e.Property(x => x.DetailsJson).HasColumnType("jsonb").IsRequired();
        });
    }
}
