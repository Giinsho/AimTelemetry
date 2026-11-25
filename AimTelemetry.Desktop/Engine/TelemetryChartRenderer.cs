using AimTelemetry.Shared.Models;
using ScottPlot;

namespace AimTelemetry.Desktop.Engine;

public enum FullscreenVisualMode
{
    ClickHeatmap = 0,
    MouseTrajectoryLines = 1,
    KnnPositionHeatmap = 2,
    TrajectoryOverKnnHeatmap = 3
}

/// <summary>
/// Shared ScottPlot 5 dark-theme rendering helpers for click heatmaps, k-NN position heatmaps,
/// heatmap-colored mouse trajectory line maps, and flick-velocity charts.
/// </summary>
public static class TelemetryChartRenderer
{
    private const int TrajectoryColorBuckets = 32;

    public static void ClearPlotAndColorBars(Plot plot)
    {
        plot.Clear();
        foreach (var colorBar in plot.Axes.GetPanels().OfType<ScottPlot.Panels.ColorBar>().ToList())
        {
            plot.Axes.Remove(colorBar);
        }
    }

    public static void ApplyDarkTheme(Plot plot, bool fullscreen = false)
    {
        plot.FigureBackground.Color = ScottPlot.Color.FromHex(fullscreen ? "#0A0D12" : "#0D1117");
        plot.DataBackground.Color = ScottPlot.Color.FromHex(fullscreen ? "#0A0D12" : "#161B22");
        plot.Axes.Color(ScottPlot.Color.FromHex("#8B949E"));
        plot.Grid.MajorLineColor = ScottPlot.Color.FromHex(fullscreen ? "#1B212A" : "#21262D");
    }

    public static void RenderHeatmap(
        ScottPlot.WPF.WpfPlot control,
        double[,] data,
        int displayW,
        int displayH,
        int srcW,
        int srcH,
        HeatmapProjectionMode mode,
        string title,
        string? colorBarLabel = null,
        bool showCrosshair = false,
        bool fullscreen = false,
        bool smooth = false)
    {
        var plot = control.Plot;
        ClearPlotAndColorBars(plot);
        ApplyDarkTheme(plot, fullscreen);

        var hm = plot.Add.Heatmap(data);
        hm.Colormap = new ScottPlot.Colormaps.Turbo();
        hm.Smooth = smooth;
        hm.Extent = new CoordinateRect(0, displayW, 0, displayH);

        AddNormalizedBoundsOverlay(plot, displayH, srcW, srcH, mode, fullscreen ? 2f : 1.5f);

        if (showCrosshair)
        {
            AddCrosshair(plot, displayW, displayH);
        }

        var cb = plot.Add.ColorBar(hm);
        if (!string.IsNullOrWhiteSpace(colorBarLabel))
        {
            cb.Label = colorBarLabel;
        }

        if (!fullscreen && !string.IsNullOrWhiteSpace(title))
        {
            plot.Title(title);
        }

        plot.XLabel($"Screen X (0 – {displayW} px)");
        plot.YLabel($"Screen Y (0 – {displayH} px)");
        plot.Axes.SetLimits(0, displayW, 0, displayH);
        control.Refresh();
    }

    /// <summary>
    /// Renders the recorded mouse trajectory over time as connected line segments colored with a
    /// Turbo heatmap gradient (by k-NN spatial density, elapsed time progression, or speed).
    /// </summary>
    public static void RenderMouseTrajectory(
        ScottPlot.WPF.WpfPlot control,
        IReadOnlyList<MouseTrajectoryPoint> points,
        int displayW,
        int displayH,
        int srcW,
        int srcH,
        HeatmapProjectionMode mode,
        TrajectoryColorMode colorMode,
        int kNeighbors,
        string title,
        double[,]? backdropKnnGrid = null,
        bool showClicks = true,
        bool showCrosshair = false,
        bool fullscreen = false,
        bool smoothBackdrop = false)
    {
        var plot = control.Plot;
        ClearPlotAndColorBars(plot);
        ApplyDarkTheme(plot, fullscreen);

        var colormap = new ScottPlot.Colormaps.Turbo();

        if (backdropKnnGrid is not null)
        {
            var hm = plot.Add.Heatmap(backdropKnnGrid);
            hm.Colormap = colormap;
            hm.Smooth = smoothBackdrop;
            hm.Extent = new CoordinateRect(0, displayW, 0, displayH);
        }

        string colorBarLabel;
        double rangeMin = 0.0;
        double rangeMax = 100.0;

        if (points.Count >= 2)
        {
            var segCount = points.Count - 1;
            var segIntensities = new double[segCount];

            switch (colorMode)
            {
                case TrajectoryColorMode.TimeProgression:
                {
                    var minT = points[0].ElapsedSeconds;
                    var maxT = points[^1].ElapsedSeconds;
                    var spanT = maxT - minT;
                    rangeMin = minT;
                    rangeMax = spanT > 1e-6 ? maxT : minT + 1.0;
                    colorBarLabel = "Elapsed Time (s)";

                    for (var i = 0; i < segCount; i++)
                    {
                        segIntensities[i] = spanT > 1e-6
                            ? Math.Clamp((points[i + 1].ElapsedSeconds - minT) / spanT, 0.0, 1.0)
                            : (double)i / Math.Max(1, segCount - 1);
                    }
                    break;
                }
                case TrajectoryColorMode.Speed:
                {
                    var (speeds, maxSpeed) = NearestNeighborHeatmap.ComputeSegmentSpeeds(points, displayW, displayH);
                    segIntensities = speeds;
                    rangeMin = 0.0;
                    rangeMax = Math.Max(1.0, maxSpeed);
                    colorBarLabel = "Speed (px/s)";
                    break;
                }
                default:
                {
                    var normCoords = new (double NormX, double NormY)[points.Count];
                    for (var i = 0; i < points.Count; i++)
                    {
                        normCoords[i] = (points[i].NormX, points[i].NormY);
                    }

                    var aspect = (double)displayW / Math.Max(1, displayH);
                    var densities = NearestNeighborHeatmap.ComputePointDensities(normCoords, kNeighbors, aspect);
                    for (var i = 0; i < segCount; i++)
                    {
                        segIntensities[i] = (densities[i] + densities[i + 1]) * 0.5;
                    }

                    rangeMin = 0.0;
                    rangeMax = 100.0;
                    colorBarLabel = $"k-NN Density (k={kNeighbors})";
                    break;
                }
            }

            // Batch segments into 32 heatmap color buckets using NaN-separated polylines
            // for smooth pan/zoom performance even with thousands of points.
            var bucketXs = new List<double>[TrajectoryColorBuckets];
            var bucketYs = new List<double>[TrajectoryColorBuckets];
            var lastSegIndex = new int[TrajectoryColorBuckets];
            Array.Fill(lastSegIndex, -2);

            for (var i = 0; i < segCount; i++)
            {
                var p0 = points[i];
                var p1 = points[i + 1];
                var x0 = p0.NormX * displayW;
                var y0 = (1.0 - p0.NormY) * displayH;
                var x1 = p1.NormX * displayW;
                var y1 = (1.0 - p1.NormY) * displayH;

                if (Math.Abs(x1 - x0) < 0.05 && Math.Abs(y1 - y0) < 0.05)
                {
                    continue;
                }

                var bucket = Math.Clamp(
                    (int)Math.Round(segIntensities[i] * (TrajectoryColorBuckets - 1)),
                    0,
                    TrajectoryColorBuckets - 1);

                bucketXs[bucket] ??= new List<double>(64);
                bucketYs[bucket] ??= new List<double>(64);

                if (lastSegIndex[bucket] == i - 1)
                {
                    bucketXs[bucket].Add(x1);
                    bucketYs[bucket].Add(y1);
                }
                else
                {
                    if (bucketXs[bucket].Count > 0)
                    {
                        bucketXs[bucket].Add(double.NaN);
                        bucketYs[bucket].Add(double.NaN);
                    }
                    bucketXs[bucket].Add(x0);
                    bucketYs[bucket].Add(y0);
                    bucketXs[bucket].Add(x1);
                    bucketYs[bucket].Add(y1);
                }

                lastSegIndex[bucket] = i;
            }

            var lineWidth = backdropKnnGrid is not null ? 1.7f : (fullscreen ? 2.2f : 1.9f);
            var alpha = backdropKnnGrid is not null ? 0.92 : 0.88;

            for (var b = 0; b < TrajectoryColorBuckets; b++)
            {
                if (bucketXs[b] is null || bucketXs[b].Count < 2)
                {
                    continue;
                }

                var t = (double)b / (TrajectoryColorBuckets - 1);
                var color = colormap.GetColor(t).WithAlpha(alpha);
                var scatter = plot.Add.Scatter(bucketXs[b].ToArray(), bucketYs[b].ToArray());
                scatter.Color = color;
                scatter.LineWidth = lineWidth;
                scatter.MarkerSize = 0;
            }

            if (showClicks)
            {
                var clickXs = new List<double>();
                var clickYs = new List<double>();
                foreach (var pt in points)
                {
                    if (pt.EventType != InputEventType.Move)
                    {
                        clickXs.Add(pt.NormX * displayW);
                        clickYs.Add((1.0 - pt.NormY) * displayH);
                    }
                }

                if (clickXs.Count > 0)
                {
                    var clickMarkers = plot.Add.ScatterPoints(clickXs.ToArray(), clickYs.ToArray());
                    clickMarkers.Color = ScottPlot.Color.FromHex("#FFFFFF").WithAlpha(0.9);
                    clickMarkers.MarkerSize = fullscreen ? 7 : 5.5f;
                    clickMarkers.MarkerShape = MarkerShape.OpenCircle;
                }
            }

            // Highlight Start (green) and End (magenta) cursor positions
            var startX = points[0].NormX * displayW;
            var startY = (1.0 - points[0].NormY) * displayH;
            var startMarker = plot.Add.Marker(startX, startY);
            startMarker.Color = ScottPlot.Color.FromHex("#3FB950");
            startMarker.Size = 9;
            startMarker.Shape = MarkerShape.FilledCircle;

            var endX = points[^1].NormX * displayW;
            var endY = (1.0 - points[^1].NormY) * displayH;
            var endMarker = plot.Add.Marker(endX, endY);
            endMarker.Color = ScottPlot.Color.FromHex("#F778BA");
            endMarker.Size = 9;
            endMarker.Shape = MarkerShape.FilledDiamond;
        }
        else
        {
            colorBarLabel = colorMode switch
            {
                TrajectoryColorMode.TimeProgression => "Elapsed Time (s)",
                TrajectoryColorMode.Speed => "Speed (px/s)",
                _ => $"k-NN Density (k={kNeighbors})"
            };
        }

        AddNormalizedBoundsOverlay(plot, displayH, srcW, srcH, mode, fullscreen ? 2f : 1.5f);

        if (showCrosshair)
        {
            AddCrosshair(plot, displayW, displayH);
        }

        var colorBar = plot.Add.ColorBar(new StaticColorAxis(colormap, new ScottPlot.Range(rangeMin, rangeMax)));
        colorBar.Label = colorBarLabel;

        if (!fullscreen && !string.IsNullOrWhiteSpace(title))
        {
            plot.Title(title);
        }

        plot.XLabel($"Screen X (0 – {displayW} px)");
        plot.YLabel($"Screen Y (0 – {displayH} px)");
        plot.Axes.SetLimits(0, displayW, 0, displayH);
        control.Refresh();
    }

    public static void RenderFlickChart(ScottPlot.WPF.WpfPlot control, List<FlickSample> samples, string title)
    {
        var plot = control.Plot;
        ClearPlotAndColorBars(plot);
        ApplyDarkTheme(plot);

        if (samples.Count > 0)
        {
            var xs = samples.Select(s => s.ElapsedSeconds).ToArray();
            var ys = samples.Select(s => s.VelocityPxPerSec).ToArray();
            var scatter = plot.Add.Scatter(xs, ys);
            scatter.Color = ScottPlot.Color.FromHex("#58A6FF");
            scatter.LineWidth = 2;
            scatter.MarkerSize = 3;
        }

        plot.Title(title);
        plot.XLabel("Elapsed Time (sec)");
        plot.YLabel("Flick Speed (px/sec)");
        plot.Axes.AutoScale();
        control.Refresh();
    }

    public static double ComputePathLengthPixels(IReadOnlyList<MouseTrajectoryPoint> points, int displayW, int displayH)
    {
        if (points.Count < 2)
        {
            return 0;
        }

        var total = 0.0;
        for (var i = 0; i < points.Count - 1; i++)
        {
            var dx = (points[i + 1].NormX - points[i].NormX) * displayW;
            var dy = (points[i + 1].NormY - points[i].NormY) * displayH;
            total += Math.Sqrt((dx * dx) + (dy * dy));
        }

        return total;
    }

    private static void AddNormalizedBoundsOverlay(
        Plot plot,
        int displayH,
        int srcW,
        int srcH,
        HeatmapProjectionMode mode,
        float lineWidth)
    {
        var (safeSrcW, safeSrcH) = CoordinateNormalizer.SanitizeResolution(srcW, srcH);
        if (mode == HeatmapProjectionMode.Normalized16By9 &&
            Math.Abs(((double)safeSrcW / safeSrcH) - (16.0 / 9.0)) > 0.02)
        {
            var (left, right, top, bottom) = CoordinateNormalizer.Get16By9ActiveBounds(safeSrcW, safeSrcH);
            var rect = plot.Add.Rectangle(left, right, displayH - bottom, displayH - top);
            rect.FillColor = ScottPlot.Colors.Transparent;
            rect.LineColor = ScottPlot.Color.FromHex("#58A6FF");
            rect.LineWidth = lineWidth;
            rect.LinePattern = LinePattern.Dashed;
        }
    }

    private static void AddCrosshair(Plot plot, int displayW, int displayH)
    {
        var vLine = plot.Add.VerticalLine(displayW / 2.0);
        vLine.Color = ScottPlot.Color.FromHex("#FFFFFF").WithAlpha(0.35);
        vLine.LineWidth = 1;
        vLine.LinePattern = LinePattern.Dotted;

        var hLine = plot.Add.HorizontalLine(displayH / 2.0);
        hLine.Color = ScottPlot.Color.FromHex("#FFFFFF").WithAlpha(0.35);
        hLine.LineWidth = 1;
        hLine.LinePattern = LinePattern.Dotted;
    }

    private sealed class StaticColorAxis : IHasColorAxis
    {
        private readonly ScottPlot.Range _range;

        public IColormap Colormap { get; }

        public StaticColorAxis(IColormap colormap, ScottPlot.Range range)
        {
            Colormap = colormap;
            _range = range;
        }

        public ScottPlot.Range GetRange() => _range;
    }
}
