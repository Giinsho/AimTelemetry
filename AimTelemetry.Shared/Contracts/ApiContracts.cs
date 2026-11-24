namespace AimTelemetry.Shared.Contracts;

public enum PlanTier
{
    Free = 0,
    Pro = 1,
    Team = 2
}

public enum TeamRole
{
    Solo = 0,
    Player = 1,
    Coach = 2,
    OrgAdmin = 3
}

public sealed record RegisterRequest(string Email, string Password, string DisplayName);
public sealed record LoginRequest(string Email, string Password);
public sealed record AuthResponse(string Token, Guid UserId, string Email, string DisplayName, PlanTier PlanTier);

public sealed record SessionMetricsDto(
    int TotalClicks,
    double AvgFlickSpeed,
    double PeakFlickSpeed,
    int ResolutionW,
    int ResolutionH,
    double DurationSec);

public sealed record SyncSessionRequest(
    Guid SessionId,
    Guid? TeamId,
    string AppName,
    double DurationSec,
    SessionMetricsDto Metrics,
    byte[] HeatmapBlob,
    string PayloadSignature);

public sealed record SyncedSessionSummaryDto(
    Guid Id,
    Guid UserId,
    string UserDisplayName,
    Guid? TeamId,
    string AppName,
    double DurationSec,
    SessionMetricsDto Metrics,
    byte[] HeatmapBlob,
    DateTimeOffset SyncedAt);

public sealed record CreateTeamRequest(string Name);
public sealed record InviteMemberRequest(string Email, TeamRole Role);
public sealed record TeamMemberDto(Guid UserId, string Email, string DisplayName, TeamRole Role);
public sealed record TeamDto(Guid Id, string Name, DateTimeOffset CreatedAt, IReadOnlyList<TeamMemberDto> Members);

public sealed record CreateCheckoutRequest(PlanTier TargetTier, string SuccessUrl, string CancelUrl);
public sealed record CheckoutSessionResponse(string CheckoutUrl, string SessionId);
