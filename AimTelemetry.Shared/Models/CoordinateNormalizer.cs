namespace AimTelemetry.Shared.Models;

public enum HeatmapProjectionMode
{
    /// <summary>
    /// Displays the session in its native captured monitor resolution (e.g. 2560x1440 or 3440x1440).
    /// </summary>
    Native = 0,

    /// <summary>
    /// Projects any monitor resolution/aspect ratio into a canonical 16:9 (1920x1080) coordinate space
    /// for apples-to-apples player comparisons.
    /// </summary>
    Normalized16By9 = 1
}

/// <summary>
/// Maps normalized [0..1] coordinates between a session's native monitor resolution
/// and the canonical 16:9 (1920x1080) comparison space without distorting aspect ratio.
/// </summary>
public static class CoordinateNormalizer
{
    public const int CanonicalWidth = 1920;
    public const int CanonicalHeight = 1080;
    public const int MinValidWidth = 320;
    public const int MinValidHeight = 200;
    public const double MinValidAspectRatio = 0.5;
    public const double MaxValidAspectRatio = 4.5;

    /// <summary>
    /// Returns true when the given dimensions represent a usable display/game window rather than
    /// a minimized (0px/1px), hidden helper, or narrow taskbar/overlay strip.
    /// </summary>
    public static bool IsValidResolution(int width, int height)
    {
        if (width < MinValidWidth || height < MinValidHeight)
        {
            return false;
        }

        var aspect = (double)width / height;
        return aspect >= MinValidAspectRatio && aspect <= MaxValidAspectRatio;
    }

    /// <summary>
    /// Returns the resolution unchanged if valid; otherwise falls back to canonical 1920x1080
    /// so degenerate 0px/minimized/taskbar sizes never collapse normalized maps into a narrow line.
    /// </summary>
    public static (int Width, int Height) SanitizeResolution(int width, int height) =>
        IsValidResolution(width, height)
            ? (width, height)
            : (CanonicalWidth, CanonicalHeight);

    /// <summary>
    /// Projects a native normalized coordinate (normX, normY) captured on (srcWidth x srcHeight)
    /// into canonical 16:9 (1920x1080) normalized [0..1] coordinates using aspect-preserving center fit.
    /// </summary>
    public static (double NormX, double NormY) ProjectTo16By9(
        double normX,
        double normY,
        int srcWidth,
        int srcHeight)
    {
        var (safeW, safeH) = SanitizeResolution(srcWidth, srcHeight);

        var scale = Math.Min((double)CanonicalWidth / safeW, (double)CanonicalHeight / safeH);
        var scaledW = safeW * scale;
        var scaledH = safeH * scale;
        var offsetX = (CanonicalWidth - scaledW) / 2.0;
        var offsetY = (CanonicalHeight - scaledH) / 2.0;

        var x1920 = offsetX + (Math.Clamp(normX, 0.0, 1.0) * scaledW);
        var y1080 = offsetY + (Math.Clamp(normY, 0.0, 1.0) * scaledH);

        return (
            Math.Clamp(x1920 / CanonicalWidth, 0.0, 1.0),
            Math.Clamp(y1080 / CanonicalHeight, 0.0, 1.0)
        );
    }

    /// <summary>
    /// Returns the pixel bounding box (left, right, top, bottom) occupied by a source resolution
    /// inside the canonical 1920x1080 frame.
    /// </summary>
    public static (double Left, double Right, double Top, double Bottom) Get16By9ActiveBounds(int srcWidth, int srcHeight)
    {
        var (safeW, safeH) = SanitizeResolution(srcWidth, srcHeight);

        var scale = Math.Min((double)CanonicalWidth / safeW, (double)CanonicalHeight / safeH);
        var scaledW = safeW * scale;
        var scaledH = safeH * scale;
        var offsetX = (CanonicalWidth - scaledW) / 2.0;
        var offsetY = (CanonicalHeight - scaledH) / 2.0;

        return (offsetX, offsetX + scaledW, offsetY, offsetY + scaledH);
    }
}
