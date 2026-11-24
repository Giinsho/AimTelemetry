using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AimTelemetry.Shared.Contracts;
using AimTelemetry.Shared.Models;
using AimTelemetry.Shared.Security;

namespace AimTelemetry.Desktop.Engine;

/// <summary>
/// HTTP client for syncing signed session summaries and heatmaps to AimTelemetry.Api.
/// </summary>
public sealed class CloudSyncClient : IDisposable
{
    private readonly HttpClient _http;
    private string? _jwtToken;

    public string ApiBaseUrl { get; set; } = "https://localhost:7142";
    public string SigningSecret { get; set; } = "dev-hmac-signing-secret-change-in-production-32chars!";
    public bool IsAuthenticated => !string.IsNullOrWhiteSpace(_jwtToken);

    public CloudSyncClient(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient();
    }

    public async Task<AuthResponse> LoginAsync(string email, string password, CancellationToken ct = default)
    {
        var response = await _http.PostAsJsonAsync(
            $"{ApiBaseUrl.TrimEnd('/')}/api/auth/login",
            new LoginRequest(email, password),
            ct);
        response.EnsureSuccessStatusCode();

        var auth = await response.Content.ReadFromJsonAsync<AuthResponse>(cancellationToken: ct)
            ?? throw new InvalidOperationException("Empty auth response.");

        SetToken(auth.Token);
        return auth;
    }

    public void SetToken(string jwt)
    {
        _jwtToken = jwt;
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
    }

    public async Task<SyncedSessionSummaryDto> SyncSessionAsync(
        SessionRecord session,
        int[,] heatmapGrid,
        double peakFlickSpeed,
        Guid? teamId = null,
        CancellationToken ct = default)
    {
        var blob = HeatmapCodec.Compress(heatmapGrid);
        var metrics = new SessionMetricsDto(
            session.TotalClicks,
            session.AvgFlickSpeed,
            peakFlickSpeed,
            session.ResolutionW,
            session.ResolutionH,
            Math.Max(0.1, session.DurationSeconds));

        var signature = PayloadSigner.ComputeSignature(
            session.Id,
            session.AppName,
            metrics.DurationSec,
            metrics,
            blob,
            SigningSecret);

        var payload = new SyncSessionRequest(
            session.Id,
            teamId,
            session.AppName,
            metrics.DurationSec,
            metrics,
            blob,
            signature);

        var response = await _http.PostAsJsonAsync(
            $"{ApiBaseUrl.TrimEnd('/')}/api/sessions/sync",
            payload,
            ct);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<SyncedSessionSummaryDto>(cancellationToken: ct)
            ?? throw new InvalidOperationException("Empty sync response.");
    }

    public async Task<List<SyncedSessionSummaryDto>> GetTeamSessionsAsync(Guid teamId, CancellationToken ct = default)
    {
        var result = await _http.GetFromJsonAsync<List<SyncedSessionSummaryDto>>(
            $"{ApiBaseUrl.TrimEnd('/')}/api/teams/{teamId:D}/sessions",
            ct);
        return result ?? [];
    }

    public void Dispose() => _http.Dispose();
}
