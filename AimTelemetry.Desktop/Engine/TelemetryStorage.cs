using System.Globalization;
using System.IO;
using System.Threading.Channels;
using AimTelemetry.Shared.Models;
using AimTelemetry.Shared.Security;
using Microsoft.Data.Sqlite;

namespace AimTelemetry.Desktop.Engine;

/// <summary>
/// Local SQLite repository (sessions.db) with WAL journaling and 500ms batched Channel ingestion.
/// </summary>
public sealed class TelemetryStorage : IAsyncDisposable
{
    private readonly string _connectionString;

    public string DatabasePath { get; }

    public TelemetryStorage(string? databasePath = null)
    {
        DatabasePath = databasePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AimTelemetry",
            "sessions.db");

        var dir = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;

            CREATE TABLE IF NOT EXISTS sessions (
                id TEXT PRIMARY KEY,
                app_name TEXT NOT NULL,
                resolution_w INTEGER NOT NULL,
                resolution_h INTEGER NOT NULL,
                started_at TEXT NOT NULL,
                ended_at TEXT NULL,
                total_clicks INTEGER NOT NULL DEFAULT 0,
                avg_flick_speed REAL NOT NULL DEFAULT 0,
                sync_status TEXT NOT NULL DEFAULT 'Pending'
            );

            CREATE TABLE IF NOT EXISTS input_events (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                session_id TEXT NOT NULL,
                timestamp_us INTEGER NOT NULL,
                event_type TEXT NOT NULL,
                dx INTEGER NOT NULL,
                dy INTEGER NOT NULL,
                norm_x REAL NOT NULL,
                norm_y REAL NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_input_events_session_id
                ON input_events(session_id);

            CREATE TABLE IF NOT EXISTS heatmap_bins (
                session_id TEXT NOT NULL,
                grid_x INTEGER NOT NULL,
                grid_y INTEGER NOT NULL,
                hit_count INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (session_id, grid_x, grid_y)
            );
            """;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task CreateSessionAsync(SessionRecord session, CancellationToken ct = default)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO sessions (id, app_name, resolution_w, resolution_h, started_at, ended_at, total_clicks, avg_flick_speed, sync_status)
            VALUES ($id, $app, $w, $h, $started, $ended, $clicks, $flick, $sync);
            """;
        cmd.Parameters.AddWithValue("$id", session.Id.ToString("D"));
        cmd.Parameters.AddWithValue("$app", session.AppName);
        cmd.Parameters.AddWithValue("$w", session.ResolutionW);
        cmd.Parameters.AddWithValue("$h", session.ResolutionH);
        cmd.Parameters.AddWithValue("$started", session.StartedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$ended", session.EndedAt?.ToString("O") ?? (object)DBNull.Value);
        cmd.Parameters.AddWithValue("$clicks", session.TotalClicks);
        cmd.Parameters.AddWithValue("$flick", session.AvgFlickSpeed);
        cmd.Parameters.AddWithValue("$sync", session.SyncStatus);

        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task FinalizeSessionAsync(
        Guid sessionId,
        string appName,
        int resolutionW,
        int resolutionH,
        DateTimeOffset endedAt,
        CancellationToken ct = default)
    {
        var flickSeries = await GetFlickVelocitySeriesAsync(sessionId, ct);
        var avgFlick = flickSeries.Count > 0 ? flickSeries.Average(f => f.VelocityPxPerSec) : 0.0;

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var countCmd = conn.CreateCommand();
        countCmd.CommandText = """
            SELECT COUNT(*) FROM input_events
            WHERE session_id = $id AND event_type != 'MOVE';
            """;
        countCmd.Parameters.AddWithValue("$id", sessionId.ToString("D"));
        var totalClicks = Convert.ToInt32(await countCmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);

        var (safeW, safeH) = CoordinateNormalizer.SanitizeResolution(resolutionW, resolutionH);

        await using var updateCmd = conn.CreateCommand();
        updateCmd.CommandText = """
            UPDATE sessions
            SET app_name = $app,
                resolution_w = $w,
                resolution_h = $h,
                ended_at = $ended,
                total_clicks = $clicks,
                avg_flick_speed = $flick
            WHERE id = $id;
            """;
        updateCmd.Parameters.AddWithValue("$id", sessionId.ToString("D"));
        updateCmd.Parameters.AddWithValue("$app", appName);
        updateCmd.Parameters.AddWithValue("$w", safeW);
        updateCmd.Parameters.AddWithValue("$h", safeH);
        updateCmd.Parameters.AddWithValue("$ended", endedAt.ToString("O"));
        updateCmd.Parameters.AddWithValue("$clicks", totalClicks);
        updateCmd.Parameters.AddWithValue("$flick", Math.Round(avgFlick, 2));

        await updateCmd.ExecuteNonQueryAsync(ct);
    }

    public async Task MarkSyncStatusAsync(Guid sessionId, string syncStatus, CancellationToken ct = default)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE sessions SET sync_status = $status WHERE id = $id;";
        cmd.Parameters.AddWithValue("$status", syncStatus);
        cmd.Parameters.AddWithValue("$id", sessionId.ToString("D"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task FlushBatchAsync(IReadOnlyList<RawInputSample> batch, CancellationToken ct = default)
    {
        if (batch.Count == 0)
        {
            return;
        }

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);

        await using var insertEvent = conn.CreateCommand();
        insertEvent.Transaction = tx;
        insertEvent.CommandText = """
            INSERT INTO input_events (session_id, timestamp_us, event_type, dx, dy, norm_x, norm_y)
            VALUES ($sid, $ts, $type, $dx, $dy, $nx, $ny);
            """;

        var pSid = insertEvent.Parameters.Add("$sid", SqliteType.Text);
        var pTs = insertEvent.Parameters.Add("$ts", SqliteType.Integer);
        var pType = insertEvent.Parameters.Add("$type", SqliteType.Text);
        var pDx = insertEvent.Parameters.Add("$dx", SqliteType.Integer);
        var pDy = insertEvent.Parameters.Add("$dy", SqliteType.Integer);
        var pNx = insertEvent.Parameters.Add("$nx", SqliteType.Real);
        var pNy = insertEvent.Parameters.Add("$ny", SqliteType.Real);

        var binCounts = new Dictionary<(string SessionId, int GridX, int GridY), int>();

        foreach (var sample in batch)
        {
            var sid = sample.SessionId.ToString("D");
            pSid.Value = sid;
            pTs.Value = sample.TimestampUs;
            pType.Value = sample.EventType switch
            {
                InputEventType.LeftClick => "LCLICK",
                InputEventType.RightClick => "RCLICK",
                InputEventType.MiddleClick => "MCLICK",
                _ => "MOVE"
            };
            pDx.Value = sample.Dx;
            pDy.Value = sample.Dy;
            pNx.Value = sample.NormX;
            pNy.Value = sample.NormY;
            await insertEvent.ExecuteNonQueryAsync(ct);

            if (sample.EventType != InputEventType.Move)
            {
                var gx = HeatmapCodec.ToGridX(sample.NormX);
                var gy = HeatmapCodec.ToGridY(sample.NormY);
                var key = (sid, gx, gy);
                binCounts[key] = binCounts.TryGetValue(key, out var existing) ? existing + 1 : 1;
            }
        }

        if (binCounts.Count > 0)
        {
            await using var upsertBin = conn.CreateCommand();
            upsertBin.Transaction = tx;
            upsertBin.CommandText = """
                INSERT INTO heatmap_bins (session_id, grid_x, grid_y, hit_count)
                VALUES ($sid, $gx, $gy, $hits)
                ON CONFLICT(session_id, grid_x, grid_y)
                DO UPDATE SET hit_count = hit_count + excluded.hit_count;
                """;

            var bSid = upsertBin.Parameters.Add("$sid", SqliteType.Text);
            var bGx = upsertBin.Parameters.Add("$gx", SqliteType.Integer);
            var bGy = upsertBin.Parameters.Add("$gy", SqliteType.Integer);
            var bHits = upsertBin.Parameters.Add("$hits", SqliteType.Integer);

            foreach (var ((sid, gx, gy), hits) in binCounts)
            {
                bSid.Value = sid;
                bGx.Value = gx;
                bGy.Value = gy;
                bHits.Value = hits;
                await upsertBin.ExecuteNonQueryAsync(ct);
            }
        }

        await tx.CommitAsync(ct);
    }

    public async Task<List<SessionRecord>> GetSessionsAsync(CancellationToken ct = default)
    {
        var results = new List<SessionRecord>();
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, app_name, resolution_w, resolution_h, started_at, ended_at, total_clicks, avg_flick_speed, sync_status
            FROM sessions
            ORDER BY started_at DESC;
            """;

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            results.Add(new SessionRecord
            {
                Id = Guid.Parse(reader.GetString(0)),
                AppName = reader.GetString(1),
                ResolutionW = reader.GetInt32(2),
                ResolutionH = reader.GetInt32(3),
                StartedAt = DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture),
                EndedAt = reader.IsDBNull(5) ? null : DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture),
                TotalClicks = reader.GetInt32(6),
                AvgFlickSpeed = reader.GetDouble(7),
                SyncStatus = reader.GetString(8)
            });
        }

        return results;
    }

    public async Task<int[,]> GetHeatmapIntGridAsync(Guid sessionId, CancellationToken ct = default)
    {
        var grid = new int[TelemetryConstants.HeatmapRows, TelemetryConstants.HeatmapCols];

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT grid_x, grid_y, hit_count
            FROM heatmap_bins
            WHERE session_id = $sid;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId.ToString("D"));

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var gx = reader.GetInt32(0);
            var gy = reader.GetInt32(1);
            var hits = reader.GetInt32(2);
            if (gy >= 0 && gy < TelemetryConstants.HeatmapRows && gx >= 0 && gx < TelemetryConstants.HeatmapCols)
            {
                grid[gy, gx] = hits;
            }
        }

        return grid;
    }

    public async Task<double[,]> GetHeatmapDoubleGridAsync(Guid sessionId, CancellationToken ct = default)
    {
        var intGrid = await GetHeatmapIntGridAsync(sessionId, ct);
        var result = new double[TelemetryConstants.HeatmapRows, TelemetryConstants.HeatmapCols];
        for (var r = 0; r < TelemetryConstants.HeatmapRows; r++)
        {
            for (var c = 0; c < TelemetryConstants.HeatmapCols; c++)
            {
                result[r, c] = intGrid[r, c];
            }
        }
        return result;
    }

    /// <summary>
    /// Builds a high-clarity click bin heatmap grid (128x72 from raw click coordinates, falling back
    /// to stored 64x36 bins if raw events are absent) in either Native or canonical 16:9 space.
    /// </summary>
    public async Task<(double[,] Grid, int DisplayWidth, int DisplayHeight)> GetProjectedHeatmapGridAsync(
        SessionRecord session,
        HeatmapProjectionMode mode,
        CancellationToken ct = default)
    {
        var (srcW, srcH) = CoordinateNormalizer.SanitizeResolution(session.ResolutionW, session.ResolutionH);
        var displayW = mode == HeatmapProjectionMode.Normalized16By9 ? CoordinateNormalizer.CanonicalWidth : srcW;
        var displayH = mode == HeatmapProjectionMode.Normalized16By9 ? CoordinateNormalizer.CanonicalHeight : srcH;

        const int rows = TelemetryConstants.DisplayBinRows;
        const int cols = TelemetryConstants.DisplayBinCols;
        var grid = new double[rows, cols];
        var foundEvents = false;

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT norm_x, norm_y
            FROM input_events
            WHERE session_id = $sid AND event_type != 'MOVE';
            """;
        cmd.Parameters.AddWithValue("$sid", session.Id.ToString("D"));

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            foundEvents = true;
            var nx = reader.GetDouble(0);
            var ny = reader.GetDouble(1);

            if (mode == HeatmapProjectionMode.Normalized16By9)
            {
                (nx, ny) = CoordinateNormalizer.ProjectTo16By9(nx, ny, srcW, srcH);
            }
            else
            {
                nx = Math.Clamp(nx, 0.0, 1.0);
                ny = Math.Clamp(ny, 0.0, 1.0);
            }

            var gx = Math.Clamp((int)(nx * cols), 0, cols - 1);
            var gy = Math.Clamp((int)(ny * rows), 0, rows - 1);
            grid[gy, gx] += 1.0;
        }

        if (!foundEvents)
        {
            var fallback = await GetHeatmapDoubleGridAsync(session.Id, ct);
            return (fallback, displayW, displayH);
        }

        return (grid, displayW, displayH);
    }

    /// <summary>
    /// Projects all click events for a session onto the canonical 16:9 (1920x1080) 64x36 integer grid.
    /// Used both for Coach Comparison and for cloud syncing.
    /// </summary>
    public async Task<int[,]> GetNormalized16By9IntGridAsync(SessionRecord session, CancellationToken ct = default)
    {
        var (srcW, srcH) = CoordinateNormalizer.SanitizeResolution(session.ResolutionW, session.ResolutionH);
        var grid = new int[TelemetryConstants.HeatmapRows, TelemetryConstants.HeatmapCols];
        var foundEvents = false;

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT norm_x, norm_y
            FROM input_events
            WHERE session_id = $sid AND event_type != 'MOVE';
            """;
        cmd.Parameters.AddWithValue("$sid", session.Id.ToString("D"));

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            foundEvents = true;
            var nx = reader.GetDouble(0);
            var ny = reader.GetDouble(1);
            var (px, py) = CoordinateNormalizer.ProjectTo16By9(nx, ny, srcW, srcH);
            var gx = HeatmapCodec.ToGridX(px);
            var gy = HeatmapCodec.ToGridY(py);
            grid[gy, gx]++;
        }

        if (!foundEvents)
        {
            return await GetHeatmapIntGridAsync(session.Id, ct);
        }

        return grid;
    }

    /// <summary>
    /// Aggregates raw mouse movement deltas into 250ms velocity buckets (pixels/sec) for the flick-velocity chart.
    /// </summary>
    public async Task<List<FlickSample>> GetFlickVelocitySeriesAsync(Guid sessionId, CancellationToken ct = default)
    {
        const long bucketUs = 250_000; // 250ms buckets
        var bucketDistances = new SortedDictionary<long, double>();

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT timestamp_us, dx, dy
            FROM input_events
            WHERE session_id = $sid AND (dx != 0 OR dy != 0)
            ORDER BY timestamp_us ASC;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId.ToString("D"));

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var ts = reader.GetInt64(0);
            var dx = reader.GetInt32(1);
            var dy = reader.GetInt32(2);
            var bucket = ts / bucketUs;
            var dist = Math.Sqrt((dx * (double)dx) + (dy * (double)dy));

            bucketDistances[bucket] = bucketDistances.TryGetValue(bucket, out var prev) ? prev + dist : dist;
        }

        var series = new List<FlickSample>(bucketDistances.Count);
        foreach (var (bucket, dist) in bucketDistances)
        {
            var elapsedSec = bucket * 0.25;
            var velocityPxPerSec = dist / 0.25;
            series.Add(new FlickSample(elapsedSec, velocityPxPerSec));
        }

        return series;
    }

    /// <summary>
    /// Loads the ordered mouse tracking trajectory (positions over time) for a session,
    /// projected into either Native resolution or canonical 16:9 (1920x1080) space.
    /// </summary>
    public async Task<(List<MouseTrajectoryPoint> Points, int DisplayWidth, int DisplayHeight, int TotalRawEvents)> GetMouseTrajectoryAsync(
        SessionRecord session,
        HeatmapProjectionMode mode,
        int maxPoints = 4000,
        CancellationToken ct = default)
    {
        var (srcW, srcH) = CoordinateNormalizer.SanitizeResolution(session.ResolutionW, session.ResolutionH);
        var displayW = mode == HeatmapProjectionMode.Normalized16By9 ? CoordinateNormalizer.CanonicalWidth : srcW;
        var displayH = mode == HeatmapProjectionMode.Normalized16By9 ? CoordinateNormalizer.CanonicalHeight : srcH;

        var raw = new List<MouseTrajectoryPoint>(2048);

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT timestamp_us, event_type, dx, dy, norm_x, norm_y
            FROM input_events
            WHERE session_id = $sid
            ORDER BY timestamp_us ASC, id ASC;
            """;
        cmd.Parameters.AddWithValue("$sid", session.Id.ToString("D"));

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var ts = reader.GetInt64(0);
            var evType = ParseEventType(reader.GetString(1));
            var dx = reader.GetInt32(2);
            var dy = reader.GetInt32(3);
            var nx = reader.GetDouble(4);
            var ny = reader.GetDouble(5);

            if (mode == HeatmapProjectionMode.Normalized16By9)
            {
                (nx, ny) = CoordinateNormalizer.ProjectTo16By9(nx, ny, srcW, srcH);
            }
            else
            {
                nx = Math.Clamp(nx, 0.0, 1.0);
                ny = Math.Clamp(ny, 0.0, 1.0);
            }

            raw.Add(new MouseTrajectoryPoint(ts, ts / 1_000_000.0, nx, ny, evType, dx, dy));
        }

        var totalRaw = raw.Count;
        if (totalRaw <= maxPoints || maxPoints < 2)
        {
            return (raw, displayW, displayH, totalRaw);
        }

        // Uniform decimation while preserving first point, last point, and all click events
        var decimated = new List<MouseTrajectoryPoint>(maxPoints);
        var stride = Math.Max(1, totalRaw / maxPoints);
        for (var i = 0; i < totalRaw; i++)
        {
            var pt = raw[i];
            if (i == 0 || i == totalRaw - 1 || pt.EventType != InputEventType.Move || (i % stride == 0))
            {
                decimated.Add(pt);
            }
        }

        return (decimated, displayW, displayH, totalRaw);
    }

    /// <summary>
    /// Computes a 2D heatmap grid using the k-Nearest Neighbor (k-NN) density algorithm
    /// over the recorded mouse path (tracked positions over time).
    /// </summary>
    public async Task<(double[,] Grid, int DisplayWidth, int DisplayHeight, int SampleCount)> GetNearestNeighborHeatmapGridAsync(
        SessionRecord session,
        HeatmapProjectionMode mode,
        bool includeMoves = true,
        int kNeighbors = TelemetryConstants.DefaultKnnNeighbors,
        int rows = TelemetryConstants.KnnHeatmapRows,
        int cols = TelemetryConstants.KnnHeatmapCols,
        CancellationToken ct = default)
    {
        var (srcW, srcH) = CoordinateNormalizer.SanitizeResolution(session.ResolutionW, session.ResolutionH);
        var displayW = mode == HeatmapProjectionMode.Normalized16By9 ? CoordinateNormalizer.CanonicalWidth : srcW;
        var displayH = mode == HeatmapProjectionMode.Normalized16By9 ? CoordinateNormalizer.CanonicalHeight : srcH;

        var points = new List<(double NormX, double NormY)>(2048);

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = includeMoves
            ? """
              SELECT norm_x, norm_y
              FROM input_events
              WHERE session_id = $sid
              ORDER BY timestamp_us ASC, id ASC;
              """
            : """
              SELECT norm_x, norm_y
              FROM input_events
              WHERE session_id = $sid AND event_type != 'MOVE'
              ORDER BY timestamp_us ASC, id ASC;
              """;
        cmd.Parameters.AddWithValue("$sid", session.Id.ToString("D"));

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var nx = reader.GetDouble(0);
            var ny = reader.GetDouble(1);
            if (mode == HeatmapProjectionMode.Normalized16By9)
            {
                (nx, ny) = CoordinateNormalizer.ProjectTo16By9(nx, ny, srcW, srcH);
            }
            else
            {
                nx = Math.Clamp(nx, 0.0, 1.0);
                ny = Math.Clamp(ny, 0.0, 1.0);
            }

            points.Add((nx, ny));
        }

        var aspect = (double)displayW / Math.Max(1, displayH);
        var grid = NearestNeighborHeatmap.BuildGrid(
            points,
            rows,
            cols,
            k: kNeighbors,
            aspectRatio: aspect);

        return (grid, displayW, displayH, points.Count);
    }

    private static InputEventType ParseEventType(string raw) => raw switch
    {
        "LCLICK" => InputEventType.LeftClick,
        "RCLICK" => InputEventType.RightClick,
        "MCLICK" => InputEventType.MiddleClick,
        _ => InputEventType.Move
    };

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Drains the bounded RawInputSample channel on a background Task and flushes into SQLite every 500ms.
/// </summary>
public sealed class TelemetryBatchWriter : IAsyncDisposable
{
    private readonly ChannelReader<RawInputSample> _reader;
    private readonly TelemetryStorage _storage;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _workerTask;

    public TelemetryBatchWriter(ChannelReader<RawInputSample> reader, TelemetryStorage storage)
    {
        _reader = reader;
        _storage = storage;
        _workerTask = Task.Run(() => RunLoopAsync(_cts.Token));
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        var buffer = new List<RawInputSample>(2048);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(TelemetryConstants.BatchFlushIntervalMs));

        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                DrainAvailable(buffer);
                if (buffer.Count > 0)
                {
                    await _storage.FlushBatchAsync(buffer, ct);
                    buffer.Clear();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Final flush on shutdown
            DrainAvailable(buffer);
            if (buffer.Count > 0)
            {
                await _storage.FlushBatchAsync(buffer, CancellationToken.None);
                buffer.Clear();
            }
        }
    }

    private void DrainAvailable(List<RawInputSample> buffer)
    {
        while (_reader.TryRead(out var sample))
        {
            buffer.Add(sample);
        }
    }

    public async Task FlushNowAsync(CancellationToken ct = default)
    {
        var buffer = new List<RawInputSample>();
        DrainAvailable(buffer);
        if (buffer.Count > 0)
        {
            await _storage.FlushBatchAsync(buffer, ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try
        {
            await _workerTask;
        }
        catch (OperationCanceledException)
        {
        }
        _cts.Dispose();
    }
}
