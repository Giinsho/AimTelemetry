using System.Text;
using System.Text.Json;
using AimTelemetry.Api.Data;
using AimTelemetry.Api.Services;
using AimTelemetry.Shared.Contracts;
using AimTelemetry.Shared.Security;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Stripe;
using Stripe.Checkout;
using PlanTier = AimTelemetry.Shared.Contracts.PlanTier;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();
builder.Services.AddSingleton<AuthService>();

builder.Services.AddDbContext<AimTelemetryDbContext>(options =>
{
    var connStr = builder.Configuration.GetConnectionString("NeonPostgres")
        ?? "Host=localhost;Database=aimtelemetry;Username=postgres;Password=postgres";
    options.UseNpgsql(connStr);
});

var jwtKey = builder.Configuration["Jwt:Key"]
    ?? "dev-jwt-secret-key-please-override-in-user-secrets-64chars-long!!";

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = builder.Configuration["Jwt:Issuer"] ?? "AimTelemetry.Api",
            ValidAudience = builder.Configuration["Jwt:Audience"] ?? "AimTelemetry.Desktop",
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey))
        };
    });

builder.Services.AddAuthorization();

var stripeSecretKey = builder.Configuration["Stripe:SecretKey"];
if (!string.IsNullOrWhiteSpace(stripeSecretKey))
{
    StripeConfiguration.ApiKey = stripeSecretKey;
}

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();
app.UseAuthentication();
app.UseAuthorization();

// ---------- AUTH ENDPOINTS ----------

app.MapPost("/api/auth/register", async (RegisterRequest req, AimTelemetryDbContext db, AuthService auth) =>
{
    var normalizedEmail = req.Email.Trim().ToLowerInvariant();
    if (await db.Users.AnyAsync(u => u.Email == normalizedEmail))
    {
        return Results.Conflict(new { error = "Email already registered." });
    }

    var user = new UserEntity
    {
        Email = normalizedEmail,
        DisplayName = req.DisplayName.Trim(),
        PasswordHash = auth.HashPassword(req.Password),
        Subscription = new SubscriptionEntity
        {
            PlanTier = PlanTier.Free,
            Status = "active"
        }
    };

    db.Users.Add(user);
    await db.SaveChangesAsync();

    var token = auth.CreateJwt(user);
    return Results.Ok(new AuthResponse(token, user.Id, user.Email, user.DisplayName, PlanTier.Free));
});

app.MapPost("/api/auth/login", async (LoginRequest req, AimTelemetryDbContext db, AuthService auth) =>
{
    var normalizedEmail = req.Email.Trim().ToLowerInvariant();
    var user = await db.Users.Include(u => u.Subscription).FirstOrDefaultAsync(u => u.Email == normalizedEmail);
    if (user is null || !auth.VerifyPassword(req.Password, user.PasswordHash))
    {
        return Results.Unauthorized();
    }

    var token = auth.CreateJwt(user);
    var tier = user.Subscription?.PlanTier ?? PlanTier.Free;
    return Results.Ok(new AuthResponse(token, user.Id, user.Email, user.DisplayName, tier));
});

// ---------- TELEMETRY SYNC ENDPOINTS (Milestone 3) ----------

app.MapPost("/api/sessions/sync", async (
    SyncSessionRequest req,
    HttpContext http,
    AimTelemetryDbContext db,
    IConfiguration config) =>
{
    var signingSecret = config["Telemetry:HmacSigningSecret"]
        ?? "dev-hmac-signing-secret-change-in-production-32chars!";

    if (!PayloadSigner.VerifySignature(req, signingSecret))
    {
        return Results.BadRequest(new { error = "Invalid HMAC-SHA256 payload signature." });
    }

    var userId = AuthService.GetUserId(http.User);
    var user = await db.Users.FindAsync(userId);
    if (user is null)
    {
        return Results.Unauthorized();
    }

    var entity = new SyncedSessionEntity
    {
        Id = req.SessionId,
        UserId = userId,
        TeamId = req.TeamId,
        AppName = req.AppName,
        DurationSec = req.DurationSec,
        MetricsJson = JsonSerializer.Serialize(req.Metrics),
        HeatmapBlob = req.HeatmapBlob,
        PayloadSignature = req.PayloadSignature,
        SyncedAt = DateTimeOffset.UtcNow
    };

    db.SyncedSessions.Add(entity);
    await db.SaveChangesAsync();

    return Results.Ok(new SyncedSessionSummaryDto(
        entity.Id,
        entity.UserId,
        user.DisplayName,
        entity.TeamId,
        entity.AppName,
        entity.DurationSec,
        req.Metrics,
        entity.HeatmapBlob,
        entity.SyncedAt));
}).RequireAuthorization();

app.MapGet("/api/sessions/mine", async (HttpContext http, AimTelemetryDbContext db) =>
{
    var userId = AuthService.GetUserId(http.User);
    var rows = await db.SyncedSessions
        .Include(s => s.User)
        .Where(s => s.UserId == userId)
        .OrderByDescending(s => s.SyncedAt)
        .Take(50)
        .ToListAsync();

    var dtos = rows.Select(s => new SyncedSessionSummaryDto(
        s.Id,
        s.UserId,
        s.User.DisplayName,
        s.TeamId,
        s.AppName,
        s.DurationSec,
        JsonSerializer.Deserialize<SessionMetricsDto>(s.MetricsJson)!,
        s.HeatmapBlob,
        s.SyncedAt)).ToList();

    return Results.Ok(dtos);
}).RequireAuthorization();

// ---------- MULTI-TENANT TEAM RBAC & COACH VIEW (Milestone 4) ----------

app.MapPost("/api/teams", async (CreateTeamRequest req, HttpContext http, AimTelemetryDbContext db) =>
{
    var userId = AuthService.GetUserId(http.User);
    var team = new TeamEntity { Name = req.Name.Trim() };
    team.Members.Add(new TeamMemberEntity
    {
        TeamId = team.Id,
        UserId = userId,
        Role = TeamRole.OrgAdmin
    });

    db.Teams.Add(team);
    db.AuditLogs.Add(new AuditLogEntity
    {
        ActorUserId = userId,
        TeamId = team.Id,
        Action = "TEAM_CREATED",
        DetailsJson = JsonSerializer.Serialize(new { team.Name })
    });

    await db.SaveChangesAsync();
    return Results.Created($"/api/teams/{team.Id}", new { team.Id, team.Name });
}).RequireAuthorization();

app.MapPost("/api/teams/{teamId:guid}/invite", async (
    Guid teamId,
    InviteMemberRequest req,
    HttpContext http,
    AimTelemetryDbContext db) =>
{
    var actorId = AuthService.GetUserId(http.User);
    var actorMembership = await db.TeamMembers.FindAsync(teamId, actorId);
    if (actorMembership is null || actorMembership.Role is not (TeamRole.Coach or TeamRole.OrgAdmin))
    {
        return Results.Forbid();
    }

    var targetUser = await db.Users.FirstOrDefaultAsync(u => u.Email == req.Email.Trim().ToLowerInvariant());
    if (targetUser is null)
    {
        return Results.NotFound(new { error = "User not found." });
    }

    var existing = await db.TeamMembers.FindAsync(teamId, targetUser.Id);
    if (existing is null)
    {
        db.TeamMembers.Add(new TeamMemberEntity
        {
            TeamId = teamId,
            UserId = targetUser.Id,
            Role = req.Role
        });
    }
    else
    {
        existing.Role = req.Role;
    }

    db.AuditLogs.Add(new AuditLogEntity
    {
        ActorUserId = actorId,
        TeamId = teamId,
        Action = "MEMBER_INVITED_OR_ROLE_CHANGED",
        DetailsJson = JsonSerializer.Serialize(new { targetUser.Email, Role = req.Role.ToString() })
    });

    await db.SaveChangesAsync();
    return Results.Ok(new { teamId, targetUser.Id, targetUser.Email, req.Role });
}).RequireAuthorization();

app.MapGet("/api/teams/{teamId:guid}/sessions", async (
    Guid teamId,
    HttpContext http,
    AimTelemetryDbContext db) =>
{
    var actorId = AuthService.GetUserId(http.User);
    var membership = await db.TeamMembers.FindAsync(teamId, actorId);
    if (membership is null || membership.Role is not (TeamRole.Coach or TeamRole.OrgAdmin))
    {
        return Results.Forbid();
    }

    var rows = await db.SyncedSessions
        .Include(s => s.User)
        .Where(s => s.TeamId == teamId)
        .OrderByDescending(s => s.SyncedAt)
        .Take(100)
        .ToListAsync();

    var dtos = rows.Select(s => new SyncedSessionSummaryDto(
        s.Id,
        s.UserId,
        s.User.DisplayName,
        s.TeamId,
        s.AppName,
        s.DurationSec,
        JsonSerializer.Deserialize<SessionMetricsDto>(s.MetricsJson)!,
        s.HeatmapBlob,
        s.SyncedAt)).ToList();

    return Results.Ok(dtos);
}).RequireAuthorization();

// ---------- STRIPE CHECKOUT & WEBHOOKS (Milestone 4) ----------

app.MapPost("/api/billing/checkout", async (
    CreateCheckoutRequest req,
    HttpContext http,
    IConfiguration config) =>
{
    var userId = AuthService.GetUserId(http.User);
    var priceId = req.TargetTier switch
    {
        PlanTier.Pro => config["Stripe:ProPriceId"],
        PlanTier.Team => config["Stripe:TeamPriceId"],
        _ => null
    };

    if (string.IsNullOrWhiteSpace(priceId))
    {
        return Results.BadRequest(new { error = "Target tier price ID is not configured." });
    }

    var options = new SessionCreateOptions
    {
        Mode = "subscription",
        SuccessUrl = req.SuccessUrl,
        CancelUrl = req.CancelUrl,
        ClientReferenceId = userId.ToString("D"),
        Metadata = new Dictionary<string, string>
        {
            ["user_id"] = userId.ToString("D"),
            ["plan_tier"] = req.TargetTier.ToString()
        },
        LineItems =
        [
            new SessionLineItemOptions { Price = priceId, Quantity = 1 }
        ]
    };

    var service = new SessionService();
    var session = await service.CreateAsync(options);
    return Results.Ok(new CheckoutSessionResponse(session.Url, session.Id));
}).RequireAuthorization();

app.MapPost("/api/billing/webhook", async (HttpRequest request, AimTelemetryDbContext db, IConfiguration config) =>
{
    using var reader = new StreamReader(request.Body);
    var json = await reader.ReadToEndAsync();
    var signature = request.Headers["Stripe-Signature"].ToString();
    var webhookSecret = config["Stripe:WebhookSecret"] ?? string.Empty;

    Event stripeEvent;
    try
    {
        stripeEvent = EventUtility.ConstructEvent(json, signature, webhookSecret);
    }
    catch (StripeException)
    {
        return Results.BadRequest(new { error = "Invalid Stripe webhook signature." });
    }

    if (stripeEvent.Type == EventTypes.CheckoutSessionCompleted &&
        stripeEvent.Data.Object is Session checkout &&
        Guid.TryParse(checkout.ClientReferenceId, out var userId))
    {
        var tier = checkout.Metadata.TryGetValue("plan_tier", out var rawTier) &&
                   Enum.TryParse<PlanTier>(rawTier, ignoreCase: true, out var parsed)
            ? parsed
            : PlanTier.Pro;

        var sub = await db.Subscriptions.FirstOrDefaultAsync(s => s.UserId == userId);
        if (sub is null)
        {
            sub = new SubscriptionEntity { UserId = userId };
            db.Subscriptions.Add(sub);
        }

        sub.StripeCustomerId = checkout.CustomerId ?? sub.StripeCustomerId;
        sub.StripeSubscriptionId = checkout.SubscriptionId;
        sub.PlanTier = tier;
        sub.Status = "active";
        sub.UpdatedAt = DateTimeOffset.UtcNow;

        db.AuditLogs.Add(new AuditLogEntity
        {
            ActorUserId = userId,
            Action = "STRIPE_SUBSCRIPTION_ACTIVATED",
            DetailsJson = JsonSerializer.Serialize(new { checkout.Id, Tier = tier.ToString() })
        });

        await db.SaveChangesAsync();
    }

    return Results.Ok();
});

app.Run();
