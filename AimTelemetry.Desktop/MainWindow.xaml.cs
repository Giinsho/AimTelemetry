using System.Collections.ObjectModel;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AimTelemetry.Desktop.Engine;
using AimTelemetry.Shared.Models;
using ScottPlot;

namespace AimTelemetry.Desktop;

public partial class MainWindow : Window
{
    private readonly Channel<RawInputSample> _channel;
    private readonly TelemetryStorage _storage;
    private readonly TelemetryBatchWriter _batchWriter;
    private readonly RawInputListener _rawInput;
    private readonly CloudSyncClient _syncClient;
    private readonly DispatcherTimer _hudTimer;
    private readonly ObservableCollection<SessionRecord> _sessions = [];

    private SessionRecord? _activeSession;
    private int _demoVariantIndex;

    private HeatmapProjectionMode SelectedSingleProjectionMode =>
        ProjectionModeCombo.SelectedIndex == 1
            ? HeatmapProjectionMode.Normalized16By9
            : HeatmapProjectionMode.Native;

    private HeatmapProjectionMode SelectedCompareProjectionMode =>
        CompareNormalize16x9Check.IsChecked == true
            ? HeatmapProjectionMode.Normalized16By9
            : HeatmapProjectionMode.Native;

    public MainWindow()
    {
        _channel = Channel.CreateBounded<RawInputSample>(new BoundedChannelOptions(TelemetryConstants.ChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        _storage = new TelemetryStorage();
        _batchWriter = new TelemetryBatchWriter(_channel.Reader, _storage);
        _rawInput = new RawInputListener(_channel.Writer);
        _syncClient = new CloudSyncClient();

        InitializeComponent();

        SessionsList.ItemsSource = _sessions;
        CompareACombo.ItemsSource = _sessions;
        CompareBCombo.ItemsSource = _sessions;

        _hudTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _hudTimer.Tick += HudTimer_Tick;

        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await _storage.InitializeAsync();
        FooterText.Text = $"Local SQLite: {_storage.DatabasePath}";
        InitializeEmptyCharts();
        await ReloadSessionsAsync();
    }

    private async void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _hudTimer.Stop();
        if (_rawInput.IsRecording)
        {
            await StopRecordingAsync();
        }

        _rawInput.Dispose();
        await _batchWriter.DisposeAsync();
        await _storage.DisposeAsync();
        _syncClient.Dispose();
    }

    private void HudTimer_Tick(object? sender, EventArgs e)
    {
        ActiveAppText.Text = $"{_rawInput.ActiveAppName} ({_rawInput.ActiveWindowWidth}×{_rawInput.ActiveWindowHeight})";
        LiveEventsText.Text = _rawInput.TotalEvents.ToString("N0");
        LiveClicksText.Text = _rawInput.TotalClicks.ToString("N0");

        if (_rawInput.IsFpsCursorLocked)
        {
            TrackingModeText.Text = "FPS RELATIVE (LOCKED)";
            TrackingModeText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF0, 0x88, 0x3E));
        }
        else
        {
            TrackingModeText.Text = "2D CURSOR";
            TrackingModeText.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x58, 0xA6, 0xFF));
        }
    }

    private void FpsScaleCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_rawInput is null)
        {
            return;
        }

        if (FpsScaleCombo?.SelectedItem is ComboBoxItem item &&
            item.Tag is string raw &&
            double.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, out var scale))
        {
            _rawInput.FpsDeltaScale = scale;
        }
    }

    private async void RecordButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_rawInput.IsRecording)
        {
            await StartRecordingAsync();
        }
        else
        {
            await StopRecordingAsync();
        }
    }

    private async Task StartRecordingAsync()
    {
        var session = new SessionRecord
        {
            Id = Guid.NewGuid(),
            AppName = "Capturing...",
            ResolutionW = 1920,
            ResolutionH = 1080,
            StartedAt = DateTimeOffset.UtcNow,
            SyncStatus = "Recording"
        };

        await _storage.CreateSessionAsync(session);
        _activeSession = session;

        _rawInput.Start(session.Id);
        _hudTimer.Start();

        StatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3F, 0xB9, 0x50));
        LiveStatusText.Text = "RECORDING — Background Win32 Raw Input active (Fullscreen & Windowed)";
        RecordButton.Content = "■ Stop Recording";
        RecordButton.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xDA, 0x36, 0x33));
    }

    private async Task StopRecordingAsync()
    {
        _hudTimer.Stop();
        _rawInput.Stop();
        await _batchWriter.FlushNowAsync();

        if (_activeSession is not null)
        {
            await _storage.FinalizeSessionAsync(
                _activeSession.Id,
                _rawInput.ActiveAppName,
                _rawInput.ActiveWindowWidth,
                _rawInput.ActiveWindowHeight,
                DateTimeOffset.UtcNow);
            await _storage.MarkSyncStatusAsync(_activeSession.Id, "Pending");
            _activeSession = null;
        }

        StatusDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x6E, 0x76, 0x81));
        LiveStatusText.Text = "Idle — Win32 Raw Input Ready (RIDEV_INPUTSINK)";
        RecordButton.Content = "● Start Recording";
        RecordButton.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x23, 0x86, 0x36));

        await ReloadSessionsAsync();
    }

    /// <summary>
    /// Generates realistic synthetic aim-trainer sessions across different monitor aspect ratios
    /// (2560x1440 16:9, 3440x1440 21:9 ultrawide, 2560x1600 16:10) to test Native vs 16:9 normalization.
    /// </summary>
    private async void DemoButton_Click(object sender, RoutedEventArgs e)
    {
        var presets = new (string Name, int W, int H)[]
        {
            ("KovaaK-QHD-16x9", 2560, 1440),
            ("KovaaK-Ultrawide-21x9", 3440, 1440),
            ("KovaaK-16x10", 2560, 1600)
        };
        var preset = presets[_demoVariantIndex++ % presets.Length];

        var rng = Random.Shared;
        var sessionId = Guid.NewGuid();
        var startedAt = DateTimeOffset.UtcNow.AddSeconds(-30);

        var session = new SessionRecord
        {
            Id = sessionId,
            AppName = preset.Name,
            ResolutionW = preset.W,
            ResolutionH = preset.H,
            StartedAt = startedAt,
            SyncStatus = "Pending"
        };

        await _storage.CreateSessionAsync(session);

        var samples = new List<RawInputSample>(1200);
        for (var i = 0; i < 1200; i++)
        {
            var tsUs = i * 25_000L; // 30 seconds at 40Hz synthetic sample rate
            var isFlickBurst = (i % 40) is >= 0 and <= 5;
            var dx = isFlickBurst ? rng.Next(-45, 46) : rng.Next(-6, 7);
            var dy = isFlickBurst ? rng.Next(-25, 26) : rng.Next(-4, 5);

            samples.Add(new RawInputSample(sessionId, tsUs, InputEventType.Move, dx, dy, 0.5, 0.5));

            if (i % 8 == 0)
            {
                // Gaussian-like cluster around crosshair center (0.5, 0.5)
                var nx = Math.Clamp(0.5 + (rng.NextDouble() + rng.NextDouble() - 1.0) * 0.28, 0.0, 1.0);
                var ny = Math.Clamp(0.5 + (rng.NextDouble() + rng.NextDouble() - 1.0) * 0.24, 0.0, 1.0);
                samples.Add(new RawInputSample(sessionId, tsUs + 500, InputEventType.LeftClick, 0, 0, nx, ny));
            }
        }

        await _storage.FlushBatchAsync(samples);
        await _storage.FinalizeSessionAsync(sessionId, session.AppName, session.ResolutionW, session.ResolutionH, DateTimeOffset.UtcNow);
        await ReloadSessionsAsync();
    }

    private async void SyncButton_Click(object sender, RoutedEventArgs e)
    {
        if (SessionsList.SelectedItem is not SessionRecord selected)
        {
            MessageBox.Show("Select a session first.", "Cloud Sync", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            // Always normalize to canonical 16:9 (1920x1080) when syncing for fair team comparisons
            var grid = await _storage.GetNormalized16By9IntGridAsync(selected);
            var flicks = await _storage.GetFlickVelocitySeriesAsync(selected.Id);
            var peak = flicks.Count > 0 ? flicks.Max(f => f.VelocityPxPerSec) : 0;

            await _syncClient.SyncSessionAsync(selected, grid, peak);
            await _storage.MarkSyncStatusAsync(selected.Id, "Synced");
            await ReloadSessionsAsync();
            FooterText.Text = $"Synced session {selected.Id:D} (16:9 normalized 1920×1080) with HMAC-SHA256 signature.";
        }
        catch (Exception ex)
        {
            FooterText.Text = $"Cloud sync failed (is AimTelemetry.Api running?): {ex.Message}";
        }
    }

    private async Task ReloadSessionsAsync()
    {
        var items = await _storage.GetSessionsAsync();
        _sessions.Clear();
        foreach (var s in items)
        {
            _sessions.Add(s);
        }

        if (_sessions.Count > 0 && SessionsList.SelectedIndex < 0)
        {
            SessionsList.SelectedIndex = 0;
        }
    }

    private async void SessionsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        await RenderSelectedSessionAsync();
    }

    private async void ProjectionModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded)
        {
            await RenderSelectedSessionAsync();
        }
    }

    private void FullscreenHeatmapButton_Click(object sender, RoutedEventArgs e)
    {
        if (SessionsList.SelectedItem is not SessionRecord session)
        {
            MessageBox.Show("Select a session first to open the fullscreen heatmap.", "Fullscreen Heatmap", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var viewer = new FullscreenHeatmapWindow(_storage, session, SelectedSingleProjectionMode)
        {
            Owner = this
        };
        viewer.ShowDialog();
    }

    private async Task RenderSelectedSessionAsync()
    {
        if (SessionsList.SelectedItem is not SessionRecord session)
        {
            return;
        }

        var mode = SelectedSingleProjectionMode;
        var (grid, displayW, displayH) = await _storage.GetProjectedHeatmapGridAsync(session, mode);
        var flicks = await _storage.GetFlickVelocitySeriesAsync(session.Id);

        var scaleLabel = mode == HeatmapProjectionMode.Normalized16By9
            ? $"16:9 Normalized 1920×1080 (from {session.ResolutionW}×{session.ResolutionH})"
            : $"Native {displayW}×{displayH}";

        RenderHeatmap(
            HeatmapPlot,
            grid,
            displayW,
            displayH,
            session.ResolutionW,
            session.ResolutionH,
            mode,
            $"{session.AppName} — {scaleLabel} ({session.TotalClicks} clicks)");

        RenderFlickChart(FlickPlot, flicks, $"{session.AppName} — Flick Velocity Over Time (px/sec)");
    }

    private async void CompareCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        await RenderComparisonAsync();
    }

    private async void CompareNormalizeCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded)
        {
            await RenderComparisonAsync();
        }
    }

    private async Task RenderComparisonAsync()
    {
        var mode = SelectedCompareProjectionMode;

        if (CompareACombo.SelectedItem is SessionRecord sessionA)
        {
            var (gridA, wA, hA) = await _storage.GetProjectedHeatmapGridAsync(sessionA, mode);
            var labelA = mode == HeatmapProjectionMode.Normalized16By9
                ? $"1920×1080 ← {sessionA.ResolutionW}×{sessionA.ResolutionH}"
                : $"{wA}×{hA}";
            RenderHeatmap(ComparePlotA, gridA, wA, hA, sessionA.ResolutionW, sessionA.ResolutionH, mode,
                $"Player A: {sessionA.AppName} [{labelA}] ({sessionA.TotalClicks} clicks)");
        }

        if (CompareBCombo.SelectedItem is SessionRecord sessionB)
        {
            var (gridB, wB, hB) = await _storage.GetProjectedHeatmapGridAsync(sessionB, mode);
            var labelB = mode == HeatmapProjectionMode.Normalized16By9
                ? $"1920×1080 ← {sessionB.ResolutionW}×{sessionB.ResolutionH}"
                : $"{wB}×{hB}";
            RenderHeatmap(ComparePlotB, gridB, wB, hB, sessionB.ResolutionW, sessionB.ResolutionH, mode,
                $"Player B: {sessionB.AppName} [{labelB}] ({sessionB.TotalClicks} clicks)");
        }
    }

    private void InitializeEmptyCharts()
    {
        var empty = new double[TelemetryConstants.HeatmapRows, TelemetryConstants.HeatmapCols];
        RenderHeatmap(HeatmapPlot, empty, 1920, 1080, 1920, 1080, HeatmapProjectionMode.Native, "Click Heatmap (Select or Record a Session)");
        RenderFlickChart(FlickPlot, [], "Flick Velocity Time-Series (px/sec)");
        RenderHeatmap(ComparePlotA, empty, 1920, 1080, 1920, 1080, HeatmapProjectionMode.Normalized16By9, "Player A Heatmap (16:9 Normalized 1920×1080)");
        RenderHeatmap(ComparePlotB, empty, 1920, 1080, 1920, 1080, HeatmapProjectionMode.Normalized16By9, "Player B Heatmap (16:9 Normalized 1920×1080)");
    }

    private static void RenderHeatmap(
        ScottPlot.WPF.WpfPlot control,
        double[,] data,
        int displayW,
        int displayH,
        int srcW,
        int srcH,
        HeatmapProjectionMode mode,
        string title)
    {
        control.Plot.Clear();
        foreach (var colorBar in control.Plot.Axes.GetPanels().OfType<ScottPlot.Panels.ColorBar>().ToList())
        {
            control.Plot.Axes.Remove(colorBar);
        }

        ApplyDarkTheme(control.Plot);

        var hm = control.Plot.Add.Heatmap(data);
        hm.Colormap = new ScottPlot.Colormaps.Turbo();
        hm.Smooth = true;
        hm.Extent = new CoordinateRect(0, displayW, 0, displayH);

        // Highlight active monitor frame when projecting a non-16:9 screen into 1920x1080
        if (mode == HeatmapProjectionMode.Normalized16By9 &&
            srcW > 0 && srcH > 0 &&
            Math.Abs(((double)srcW / srcH) - (16.0 / 9.0)) > 0.02)
        {
            var (left, right, top, bottom) = CoordinateNormalizer.Get16By9ActiveBounds(srcW, srcH);
            var rect = control.Plot.Add.Rectangle(left, right, displayH - bottom, displayH - top);
            rect.FillColor = ScottPlot.Colors.Transparent;
            rect.LineColor = ScottPlot.Color.FromHex("#58A6FF");
            rect.LineWidth = 1.5f;
            rect.LinePattern = LinePattern.Dashed;
        }

        control.Plot.Add.ColorBar(hm);
        control.Plot.Title(title);
        control.Plot.XLabel($"Screen X (0 – {displayW} px)");
        control.Plot.YLabel($"Screen Y (0 – {displayH} px)");
        control.Plot.Axes.SetLimits(0, displayW, 0, displayH);
        control.Refresh();
    }

    private static void RenderFlickChart(ScottPlot.WPF.WpfPlot control, List<FlickSample> samples, string title)
    {
        control.Plot.Clear();
        foreach (var colorBar in control.Plot.Axes.GetPanels().OfType<ScottPlot.Panels.ColorBar>().ToList())
        {
            control.Plot.Axes.Remove(colorBar);
        }

        ApplyDarkTheme(control.Plot);

        if (samples.Count > 0)
        {
            var xs = samples.Select(s => s.ElapsedSeconds).ToArray();
            var ys = samples.Select(s => s.VelocityPxPerSec).ToArray();
            var scatter = control.Plot.Add.Scatter(xs, ys);
            scatter.Color = ScottPlot.Color.FromHex("#58A6FF");
            scatter.LineWidth = 2;
            scatter.MarkerSize = 3;
        }

        control.Plot.Title(title);
        control.Plot.XLabel("Elapsed Time (sec)");
        control.Plot.YLabel("Flick Speed (px/sec)");
        control.Plot.Axes.AutoScale();
        control.Refresh();
    }

    private static void ApplyDarkTheme(Plot plot)
    {
        plot.FigureBackground.Color = ScottPlot.Color.FromHex("#0D1117");
        plot.DataBackground.Color = ScottPlot.Color.FromHex("#161B22");
        plot.Axes.Color(ScottPlot.Color.FromHex("#8B949E"));
        plot.Grid.MajorLineColor = ScottPlot.Color.FromHex("#21262D");
    }
}
