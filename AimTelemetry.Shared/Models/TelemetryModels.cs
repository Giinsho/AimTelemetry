namespace AimTelemetry.Shared.Models;

public static class TelemetryConstants
{
    public const int HeatmapCols = 64;
    public const int HeatmapRows = 36;
    public const int DisplayBinCols = 128;
    public const int DisplayBinRows = 72;
    public const int KnnHeatmapCols = 192;
    public const int KnnHeatmapRows = 108;
    public const int DefaultKnnNeighbors = 12;
    public const int BatchFlushIntervalMs = 500;
    public const int ChannelCapacity = 32_768;
}

public enum InputEventType
{
    Move = 0,
    LeftClick = 1,
    RightClick = 2,
    MiddleClick = 3
}

public enum HeatmapAlgorithm
{
    RawBins = 0,
    NearestNeighborKnn = 1
}

public enum TrajectoryColorMode
{
    NearestNeighborDensity = 0,
    TimeProgression = 1,
    Speed = 2
}

/// <summary>
/// Zero-allocation value type pushed from the Win32 Raw Input loop into the bounded Channel.
/// </summary>
public readonly record struct RawInputSample(
    Guid SessionId,
    long TimestampUs,
    InputEventType EventType,
    int Dx,
    int Dy,
    double NormX,
    double NormY);

public sealed class SessionRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string AppName { get; set; } = "Unknown";
    public int ResolutionW { get; set; }
    public int ResolutionH { get; set; }
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EndedAt { get; set; }
    public int TotalClicks { get; set; }
    public double AvgFlickSpeed { get; set; }
    public string SyncStatus { get; set; } = "Pending";

    public double DurationSeconds =>
        ((EndedAt ?? DateTimeOffset.UtcNow) - StartedAt).TotalSeconds;
}

public readonly record struct HeatmapBin(int GridX, int GridY, int HitCount);

public readonly record struct FlickSample(double ElapsedSeconds, double VelocityPxPerSec);

public readonly record struct MouseTrajectoryPoint(
    long TimestampUs,
    double ElapsedSeconds,
    double NormX,
    double NormY,
    InputEventType EventType,
    int Dx,
    int Dy);
