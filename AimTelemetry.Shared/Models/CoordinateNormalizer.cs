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
/// Maps normalized [0..1] click coordinates between a session's native monitor resolution
/// and the canonical 16:9 (1920x1080) comparison space without distorting aspect ratio.
/// </summary>
public static class CoordinateNormalizer
{
    public const int CanonicalWidth = 1920;
    public const int CanonicalHeight = 1080;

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
        if (srcWidth <= 0 || srcHeight <= 0)
        {
            return (Math.Clamp(normX, 0.0, 1.0), Math.Clamp(normY, 0.0, 1.0));
        }

        var scale = Math.Min((double)CanonicalWidth / srcWidth, (double)CanonicalHeight / srcHeight);
        var scaledW = srcWidth * scale;
        var scaledH = srcHeight * scale;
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
        if (srcWidth <= 0 || srcHeight <= 0)
        {
            return (0, CanonicalWidth, 0, CanonicalHeight);
        }

        var scale = Math.Min((double)CanonicalWidth / srcWidth, (double)CanonicalHeight / srcHeight);
        var scaledW = srcWidth * scale;
        var scaledH = srcHeight * scale;
        var offsetX = (CanonicalWidth - scaledW) / 2.0;
        var offsetY = (CanonicalHeight - scaledH) / 2.0;

        return (offsetX, offsetX + scaledW, offsetY, offsetY + scaledH);
    }
}
