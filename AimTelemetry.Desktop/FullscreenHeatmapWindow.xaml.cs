using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AimTelemetry.Desktop.Engine;
using AimTelemetry.Shared.Models;

namespace AimTelemetry.Desktop;

public partial class FullscreenHeatmapWindow : Window
{
    private readonly TelemetryStorage _storage;
    private readonly SessionRecord _session;
    private readonly TrajectoryColorMode _trajectoryColorMode;
    private readonly int _kNeighbors;

    private HeatmapProjectionMode _mode;
    private FullscreenVisualMode _visualMode;

    public FullscreenHeatmapWindow(
        TelemetryStorage storage,
        SessionRecord session,
        HeatmapProjectionMode initialMode,
        FullscreenVisualMode initialVisualMode = FullscreenVisualMode.ClickHeatmap,
        TrajectoryColorMode trajectoryColorMode = TrajectoryColorMode.NearestNeighborDensity,
        int kNeighbors = TelemetryConstants.DefaultKnnNeighbors)
    {
        InitializeComponent();
        _storage = storage;
        _session = session;
        _mode = initialMode;
        _visualMode = initialVisualMode;
        _trajectoryColorMode = trajectoryColorMode;
        _kNeighbors = kNeighbors;

        VisualModeCombo.SelectedIndex = (int)initialVisualMode;
        Loaded += async (_, _) => await RenderAsync();
    }

    private async Task RenderAsync()
    {
        var (nativeW, nativeH) = CoordinateNormalizer.SanitizeResolution(_session.ResolutionW, _session.ResolutionH);
        var showCrosshair = CrosshairCheck.IsChecked == true;
        var smooth = SmoothCheck.IsChecked == true;

        NativeModeBtn.Content = $"Native ({nativeW}×{nativeH})";
        NativeModeBtn.Background = _mode == HeatmapProjectionMode.Native
            ? new SolidColorBrush(Color.FromRgb(0x1F, 0x6F, 0xEB))
            : new SolidColorBrush(Color.FromRgb(0x21, 0x26, 0x2D));
        Norm16x9ModeBtn.Background = _mode == HeatmapProjectionMode.Normalized16By9
            ? new SolidColorBrush(Color.FromRgb(0x1F, 0x6F, 0xEB))
            : new SolidColorBrush(Color.FromRgb(0x21, 0x26, 0x2D));

        switch (_visualMode)
        {
            case FullscreenVisualMode.MouseTrajectoryLines:
            {
                var (points, displayW, displayH, totalEvents) = await _storage.GetMouseTrajectoryAsync(_session, _mode, maxPoints: 5000);
                TitleText.Text = $"{_session.AppName} — Mouse Path Over Time ({totalEvents:N0} events)";
                SubtitleText.Text = FormatSubtitle(displayW, displayH, nativeW, nativeH);

                TelemetryChartRenderer.RenderMouseTrajectory(
                    FullHeatmapPlot,
                    points,
                    displayW,
                    displayH,
                    nativeW,
                    nativeH,
                    _mode,
                    _trajectoryColorMode,
                    _kNeighbors,
                    string.Empty,
                    backdropKnnGrid: null,
                    showClicks: true,
                    showCrosshair: showCrosshair,
                    fullscreen: true);
                break;
            }
            case FullscreenVisualMode.KnnPositionHeatmap:
            {
                var (grid, displayW, displayH, sampleCount) = await Task.Run(() =>
                    _storage.GetNearestNeighborHeatmapGridAsync(_session, _mode, includeMoves: true, kNeighbors: _kNeighbors));
                TitleText.Text = $"{_session.AppName} — k-NN Position Heatmap (k={_kNeighbors}, {sampleCount:N0} positions)";
                SubtitleText.Text = FormatSubtitle(displayW, displayH, nativeW, nativeH);

                TelemetryChartRenderer.RenderHeatmap(
                    FullHeatmapPlot,
                    grid,
                    displayW,
                    displayH,
                    nativeW,
                    nativeH,
                    _mode,
                    string.Empty,
                    colorBarLabel: "k-NN Intensity",
                    showCrosshair: showCrosshair,
                    fullscreen: true,
                    smooth: smooth);
                break;
            }
            case FullscreenVisualMode.TrajectoryOverKnnHeatmap:
            {
                var trajectoryTask = _storage.GetMouseTrajectoryAsync(_session, _mode, maxPoints: 5000);
                var knnTask = Task.Run(() =>
                    _storage.GetNearestNeighborHeatmapGridAsync(_session, _mode, includeMoves: true, kNeighbors: _kNeighbors));

                var (points, displayW, displayH, totalEvents) = await trajectoryTask;
                var (grid, _, _, _) = await knnTask;

                TitleText.Text = $"{_session.AppName} — Path + k-NN Overlay (k={_kNeighbors}, {totalEvents:N0} events)";
                SubtitleText.Text = FormatSubtitle(displayW, displayH, nativeW, nativeH);

                TelemetryChartRenderer.RenderMouseTrajectory(
                    FullHeatmapPlot,
                    points,
                    displayW,
                    displayH,
                    nativeW,
                    nativeH,
                    _mode,
                    _trajectoryColorMode,
                    _kNeighbors,
                    string.Empty,
                    backdropKnnGrid: grid,
                    showClicks: true,
                    showCrosshair: showCrosshair,
                    fullscreen: true,
                    smoothBackdrop: smooth);
                break;
            }
            default:
            {
                var (grid, displayW, displayH) = await _storage.GetProjectedHeatmapGridAsync(_session, _mode);
                TitleText.Text = $"{_session.AppName} — Fullscreen Click Heatmap ({_session.TotalClicks:N0} clicks)";
                SubtitleText.Text = FormatSubtitle(displayW, displayH, nativeW, nativeH);

                TelemetryChartRenderer.RenderHeatmap(
                    FullHeatmapPlot,
                    grid,
                    displayW,
                    displayH,
                    nativeW,
                    nativeH,
                    _mode,
                    string.Empty,
                    colorBarLabel: "Click Hits",
                    showCrosshair: showCrosshair,
                    fullscreen: true,
                    smooth: smooth);
                break;
            }
        }
    }

    private string FormatSubtitle(int displayW, int displayH, int nativeW, int nativeH) =>
        _mode == HeatmapProjectionMode.Native
            ? $"Native Monitor Space: {displayW}×{displayH} (1:1 screen)"
            : $"Normalized 16:9 Space: 1920×1080 (projected from {nativeW}×{nativeH})";

    private async void VisualModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        _visualMode = VisualModeCombo.SelectedIndex switch
        {
            1 => FullscreenVisualMode.MouseTrajectoryLines,
            2 => FullscreenVisualMode.KnnPositionHeatmap,
            3 => FullscreenVisualMode.TrajectoryOverKnnHeatmap,
            _ => FullscreenVisualMode.ClickHeatmap
        };

        await RenderAsync();
    }

    private async void NativeModeBtn_Click(object sender, RoutedEventArgs e)
    {
        _mode = HeatmapProjectionMode.Native;
        await RenderAsync();
    }

    private async void Norm16x9ModeBtn_Click(object sender, RoutedEventArgs e)
    {
        _mode = HeatmapProjectionMode.Normalized16By9;
        await RenderAsync();
    }

    private async void CrosshairCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded)
        {
            await RenderAsync();
        }
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
        }
    }
}
