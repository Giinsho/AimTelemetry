using AimTelemetry.Shared.Contracts;

namespace AimTelemetry.Api.Data;

public sealed class UserEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Email { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public SubscriptionEntity? Subscription { get; set; }
    public List<TeamMemberEntity> TeamMemberships { get; set; } = [];
    public List<SyncedSessionEntity> SyncedSessions { get; set; } = [];
}

public sealed class TeamEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<TeamMemberEntity> Members { get; set; } = [];
}

public sealed class TeamMemberEntity
{
    public Guid TeamId { get; set; }
    public TeamEntity Team { get; set; } = null!;

    public Guid UserId { get; set; }
    public UserEntity User { get; set; } = null!;

    public TeamRole Role { get; set; } = TeamRole.Player;
    public DateTimeOffset JoinedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class SyncedSessionEntity
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public UserEntity User { get; set; } = null!;

    public Guid? TeamId { get; set; }
    public string AppName { get; set; } = string.Empty;
    public double DurationSec { get; set; }
    public string MetricsJson { get; set; } = "{}";
    public byte[] HeatmapBlob { get; set; } = [];
    public string PayloadSignature { get; set; } = string.Empty;
    public DateTimeOffset SyncedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class SubscriptionEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public UserEntity User { get; set; } = null!;

    public string StripeCustomerId { get; set; } = string.Empty;
    public string? StripeSubscriptionId { get; set; }
    public PlanTier PlanTier { get; set; } = PlanTier.Free;
    public string Status { get; set; } = "active";
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class AuditLogEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? ActorUserId { get; set; }
    public Guid? TeamId { get; set; }
    public string Action { get; set; } = string.Empty;
    public string DetailsJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
