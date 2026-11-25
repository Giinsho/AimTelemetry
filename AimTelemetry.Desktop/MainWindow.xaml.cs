using System.Collections.ObjectModel;
using System.Globalization;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using AimTelemetry.Desktop.Engine;
using AimTelemetry.Shared.Models;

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

    private HeatmapProjectionMode SelectedSingleProjectionMode =>
        ProjectionModeCombo.SelectedIndex == 1
            ? HeatmapProjectionMode.Normalized16By9
            : HeatmapProjectionMode.Native;

    private HeatmapAlgorithm SelectedHeatmapAlgorithm =>
        HeatmapAlgorithmCombo.SelectedIndex == 1
            ? HeatmapAlgorithm.NearestNeighborKnn
            : HeatmapAlgorithm.RawBins;

    private TrajectoryColorMode SelectedTrajectoryColorMode =>
        TrajectoryColorCombo.SelectedIndex switch
        {
            1 => TrajectoryColorMode.TimeProgression,
            2 => TrajectoryColorMode.Speed,
            _ => TrajectoryColorMode.NearestNeighborDensity
        };

    private int SelectedKnnNeighbors
    {
        get
        {
            if (KnnNeighborsCombo?.SelectedItem is ComboBoxItem item &&
                item.Tag is string raw &&
                int.TryParse(raw, CultureInfo.InvariantCulture, out var k))
            {
                return k;
            }
            return TelemetryConstants.DefaultKnnNeighbors;
        }
    }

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
            TrackingModeText.Foreground = new SolidColorBrush(Color.FromRgb(0xF0, 0x88, 0x3E));
        }
        else
        {
            TrackingModeText.Text = "2D CURSOR";
            TrackingModeText.Foreground = new SolidColorBrush(Color.FromRgb(0x58, 0xA6, 0xFF));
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
            double.TryParse(raw, CultureInfo.InvariantCulture, out var scale))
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
        var screenW = Math.Max(1, (int)Math.Round(SystemParameters.PrimaryScreenWidth));
        var screenH = Math.Max(1, (int)Math.Round(SystemParameters.PrimaryScreenHeight));

        var session = new SessionRecord
        {
            Id = Guid.NewGuid(),
            AppName = "Capturing...",
            ResolutionW = screenW,
            ResolutionH = screenH,
            StartedAt = DateTimeOffset.UtcNow,
            SyncStatus = "Recording"
        };

        await _storage.CreateSessionAsync(session);
        _activeSession = session;

        _rawInput.Start(session.Id);
        _hudTimer.Start();

        StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0x3F, 0xB9, 0x50));
        LiveStatusText.Text = "RECORDING — Background Win32 Raw Input active (Fullscreen & Windowed)";
        RecordButton.Content = "■ Stop Recording";
        RecordButton.Background = new SolidColorBrush(Color.FromRgb(0xDA, 0x36, 0x33));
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

        StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0x6E, 0x76, 0x81));
        LiveStatusText.Text = "Idle — Win32 Raw Input Ready (RIDEV_INPUTSINK)";
        RecordButton.Content = "● Start Recording";
        RecordButton.Background = new SolidColorBrush(Color.FromRgb(0x23, 0x86, 0x36));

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
        var previousSelectedId = (SessionsList.SelectedItem as SessionRecord)?.Id;
        var items = await _storage.GetSessionsAsync();
        _sessions.Clear();
        foreach (var s in items)
        {
            _sessions.Add(s);
        }

        if (_sessions.Count > 0)
        {
            var match = previousSelectedId is not null
                ? _sessions.FirstOrDefault(s => s.Id == previousSelectedId)
                : null;
            SessionsList.SelectedItem = match ?? _sessions[0];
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

    private async void HeatmapAlgorithmCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded)
        {
            await RenderSelectedSessionAsync();
        }
    }

    private async void HeatmapSmoothCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded)
        {
            await RenderSelectedSessionAsync();
        }
    }

    private async void TrajectoryOption_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded)
        {
            await RenderSelectedSessionAsync();
        }
    }

    private void FullscreenHeatmapButton_Click(object sender, RoutedEventArgs e)
    {
        OpenFullscreenViewer(
            SelectedHeatmapAlgorithm == HeatmapAlgorithm.NearestNeighborKnn
                ? FullscreenVisualMode.KnnPositionHeatmap
                : FullscreenVisualMode.ClickHeatmap);
    }

    private void FullscreenTrackingButton_Click(object sender, RoutedEventArgs e)
    {
        var initialMode = TrajectoryBackdropCheck.IsChecked == true
            ? FullscreenVisualMode.TrajectoryOverKnnHeatmap
            : FullscreenVisualMode.MouseTrajectoryLines;
        OpenFullscreenViewer(initialMode);
    }

    private void OpenFullscreenViewer(FullscreenVisualMode initialVisualMode)
    {
        if (SessionsList.SelectedItem is not SessionRecord session)
        {
            MessageBox.Show("Select a session first to open the fullscreen visualization.", "Fullscreen Viewer", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var viewer = new FullscreenHeatmapWindow(
            _storage,
            session,
            SelectedSingleProjectionMode,
            initialVisualMode,
            SelectedTrajectoryColorMode,
            SelectedKnnNeighbors)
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
        var algorithm = SelectedHeatmapAlgorithm;
        var kNeighbors = SelectedKnnNeighbors;
        var colorMode = SelectedTrajectoryColorMode;
        var showClicks = TrajectoryClicksCheck.IsChecked == true;
        var showBackdrop = TrajectoryBackdropCheck.IsChecked == true;
        var smoothHeatmap = SmoothHeatmapCheck.IsChecked == true;

        var (safeSrcW, safeSrcH) = CoordinateNormalizer.SanitizeResolution(session.ResolutionW, session.ResolutionH);
        var flicksTask = _storage.GetFlickVelocitySeriesAsync(session.Id);
        var trajectoryTask = _storage.GetMouseTrajectoryAsync(session, mode, maxPoints: 4000);
        var positionKnnTask = Task.Run(() => _storage.GetNearestNeighborHeatmapGridAsync(
            session,
            mode,
            includeMoves: true,
            kNeighbors: kNeighbors));

        var flicks = await flicksTask;
        var (trajectoryPoints, trajW, trajH, totalRawEvents) = await trajectoryTask;
        var (posKnnGrid, posW, posH, posSamples) = await positionKnnTask;

        double[,] primaryGrid;
        int displayW;
        int displayH;
        string heatmapLabel;
        string colorBarLabel;

        if (algorithm == HeatmapAlgorithm.NearestNeighborKnn)
        {
            // Nearest-neighbor heatmap is computed from the full tracked mouse path
            primaryGrid = posKnnGrid;
            displayW = posW;
            displayH = posH;
            heatmapLabel = $"Mouse Path Heatmap (k-NN, k={kNeighbors}, {posSamples:N0} positions)";
            colorBarLabel = "k-NN Path Density";
        }
        else
        {
            var (binGrid, w, h) = await _storage.GetProjectedHeatmapGridAsync(session, mode);
            primaryGrid = binGrid;
            displayW = w;
            displayH = h;
            heatmapLabel = $"Click Bins ({session.TotalClicks:N0} clicks)";
            colorBarLabel = "Click Hits";
        }

        var scaleLabel = mode == HeatmapProjectionMode.Normalized16By9
            ? $"16:9 Normalized 1920×1080 (from {safeSrcW}×{safeSrcH})"
            : $"Native {displayW}×{displayH}";

        // Tab 1: Primary Heatmap (k-NN Mouse Path or Click Bins) + Flick Velocity
        TelemetryChartRenderer.RenderHeatmap(
            HeatmapPlot,
            primaryGrid,
            displayW,
            displayH,
            safeSrcW,
            safeSrcH,
            mode,
            $"{session.AppName} — {heatmapLabel} | {scaleLabel}",
            colorBarLabel,
            smooth: smoothHeatmap);

        TelemetryChartRenderer.RenderFlickChart(
            FlickPlot,
            flicks,
            $"{session.AppName} — Flick Velocity Over Time (px/sec)");

        // Tab 2: Mouse Tracking Path (Colored Lines) + Mouse Path k-NN Heatmap
        var pathPx = TelemetryChartRenderer.ComputePathLengthPixels(trajectoryPoints, trajW, trajH);
        TrajectoryStatsText.Text = $"{totalRawEvents:N0} tracked events  |  Path: {pathPx:N0} px";

        var modeName = colorMode switch
        {
            TrajectoryColorMode.TimeProgression => "Colored by Time Progression",
            TrajectoryColorMode.Speed => "Colored by Movement Speed",
            _ => $"Colored by k-NN Density (k={kNeighbors})"
        };

        TelemetryChartRenderer.RenderMouseTrajectory(
            TrajectoryPlot,
            trajectoryPoints,
            trajW,
            trajH,
            safeSrcW,
            safeSrcH,
            mode,
            colorMode,
            kNeighbors,
            $"{session.AppName} — Mouse Path Over Time ({modeName}) | {scaleLabel}",
            backdropKnnGrid: showBackdrop ? posKnnGrid : null,
            showClicks: showClicks,
            smoothBackdrop: smoothHeatmap);

        TelemetryChartRenderer.RenderHeatmap(
            PositionKnnHeatmapPlot,
            posKnnGrid,
            posW,
            posH,
            safeSrcW,
            safeSrcH,
            mode,
            $"{session.AppName} — Mouse Path Heatmap (k-Nearest Neighbor, k={kNeighbors}, {posSamples:N0} positions)",
            colorBarLabel: "k-NN Path Intensity",
            smooth: smoothHeatmap);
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
            TelemetryChartRenderer.RenderHeatmap(
                ComparePlotA,
                gridA,
                wA,
                hA,
                sessionA.ResolutionW,
                sessionA.ResolutionH,
                mode,
                $"Player A: {sessionA.AppName} [{labelA}] ({sessionA.TotalClicks} clicks)",
                "Click Hits");
        }

        if (CompareBCombo.SelectedItem is SessionRecord sessionB)
        {
            var (gridB, wB, hB) = await _storage.GetProjectedHeatmapGridAsync(sessionB, mode);
            var labelB = mode == HeatmapProjectionMode.Normalized16By9
                ? $"1920×1080 ← {sessionB.ResolutionW}×{sessionB.ResolutionH}"
                : $"{wB}×{hB}";
            TelemetryChartRenderer.RenderHeatmap(
                ComparePlotB,
                gridB,
                wB,
                hB,
                sessionB.ResolutionW,
                sessionB.ResolutionH,
                mode,
                $"Player B: {sessionB.AppName} [{labelB}] ({sessionB.TotalClicks} clicks)",
                "Click Hits");
        }
    }

    private void InitializeEmptyCharts()
    {
        var empty = new double[TelemetryConstants.HeatmapRows, TelemetryConstants.HeatmapCols];
        TelemetryChartRenderer.RenderHeatmap(HeatmapPlot, empty, 1920, 1080, 1920, 1080, HeatmapProjectionMode.Native, "Click Heatmap (Select or Record a Session)", "Density");
        TelemetryChartRenderer.RenderFlickChart(FlickPlot, [], "Flick Velocity Time-Series (px/sec)");
        TelemetryChartRenderer.RenderMouseTrajectory(
            TrajectoryPlot,
            [],
            1920,
            1080,
            1920,
            1080,
            HeatmapProjectionMode.Native,
            TrajectoryColorMode.NearestNeighborDensity,
            TelemetryConstants.DefaultKnnNeighbors,
            "Mouse Path Over Time (Record a Session to View Trajectory Lines)");
        TelemetryChartRenderer.RenderHeatmap(PositionKnnHeatmapPlot, empty, 1920, 1080, 1920, 1080, HeatmapProjectionMode.Native, "Mouse Position Heatmap (k-Nearest Neighbor)", "k-NN Intensity");
        TelemetryChartRenderer.RenderHeatmap(ComparePlotA, empty, 1920, 1080, 1920, 1080, HeatmapProjectionMode.Normalized16By9, "Player A Heatmap (16:9 Normalized 1920×1080)", "Click Hits");
        TelemetryChartRenderer.RenderHeatmap(ComparePlotB, empty, 1920, 1080, 1920, 1080, HeatmapProjectionMode.Normalized16By9, "Player B Heatmap (16:9 Normalized 1920×1080)", "Click Hits");
    }
}
