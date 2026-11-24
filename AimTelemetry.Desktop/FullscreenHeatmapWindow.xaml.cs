using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using AimTelemetry.Desktop.Engine;
using AimTelemetry.Shared.Models;
using ScottPlot;

namespace AimTelemetry.Desktop;

public partial class FullscreenHeatmapWindow : Window
{
    private readonly TelemetryStorage _storage;
    private readonly SessionRecord _session;
    private HeatmapProjectionMode _mode;

    public FullscreenHeatmapWindow(TelemetryStorage storage, SessionRecord session, HeatmapProjectionMode initialMode)
    {
        InitializeComponent();
        _storage = storage;
        _session = session;
        _mode = initialMode;

        Loaded += async (_, _) => await RenderAsync();
    }

    private async Task RenderAsync()
    {
        var (grid, displayW, displayH) = await _storage.GetProjectedHeatmapGridAsync(_session, _mode);

        var nativeW = _session.ResolutionW > 0 ? _session.ResolutionW : CoordinateNormalizer.CanonicalWidth;
        var nativeH = _session.ResolutionH > 0 ? _session.ResolutionH : CoordinateNormalizer.CanonicalHeight;

        NativeModeBtn.Content = $"Native ({nativeW}×{nativeH})";
        NativeModeBtn.Background = _mode == HeatmapProjectionMode.Native
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1F, 0x6F, 0xEB))
            : new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x21, 0x26, 0x2D));
        Norm16x9ModeBtn.Background = _mode == HeatmapProjectionMode.Normalized16By9
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1F, 0x6F, 0xEB))
            : new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x21, 0x26, 0x2D));

        TitleText.Text = $"{_session.AppName} — Fullscreen Heatmap ({_session.TotalClicks:N0} clicks)";
        SubtitleText.Text = _mode == HeatmapProjectionMode.Native
            ? $"Native Monitor Space: {displayW}×{displayH} (1:1 test screen)"
            : $"Normalized 16:9 Space: 1920×1080 (projected from {nativeW}×{nativeH})";

        var plot = FullHeatmapPlot.Plot;
        plot.Clear();
        foreach (var colorBar in plot.Axes.GetPanels().OfType<ScottPlot.Panels.ColorBar>().ToList())
        {
            plot.Axes.Remove(colorBar);
        }

        plot.FigureBackground.Color = ScottPlot.Color.FromHex("#0A0D12");
        plot.DataBackground.Color = ScottPlot.Color.FromHex("#0A0D12");
        plot.Axes.Color(ScottPlot.Color.FromHex("#8B949E"));
        plot.Grid.MajorLineColor = ScottPlot.Color.FromHex("#1B212A");

        var hm = plot.Add.Heatmap(grid);
        hm.Colormap = new ScottPlot.Colormaps.Turbo();
        hm.Smooth = true;
        hm.Extent = new CoordinateRect(0, displayW, 0, displayH);

        // Draw active monitor bounds when projecting a non-16:9 screen into 1920x1080
        if (_mode == HeatmapProjectionMode.Normalized16By9 &&
            Math.Abs(((double)nativeW / nativeH) - (16.0 / 9.0)) > 0.02)
        {
            var (left, right, top, bottom) = CoordinateNormalizer.Get16By9ActiveBounds(nativeW, nativeH);
            var rect = plot.Add.Rectangle(left, right, displayH - bottom, displayH - top);
            rect.FillColor = ScottPlot.Colors.Transparent;
            rect.LineColor = ScottPlot.Color.FromHex("#58A6FF");
            rect.LineWidth = 2;
            rect.LinePattern = LinePattern.Dashed;
        }

        if (CrosshairCheck.IsChecked == true)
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

        plot.Add.ColorBar(hm);
        plot.Axes.SetLimits(0, displayW, 0, displayH);
        plot.XLabel($"Screen X (0 – {displayW} px)");
        plot.YLabel($"Screen Y (0 – {displayH} px)");

        FullHeatmapPlot.Refresh();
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
