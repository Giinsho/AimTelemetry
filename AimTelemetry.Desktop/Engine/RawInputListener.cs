using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using System.Windows.Interop;
using System.Windows.Threading;
using AimTelemetry.Shared.Models;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input;

namespace AimTelemetry.Desktop.Engine;

/// <summary>
/// Dual-mode Win32 Raw Input listener running on a dedicated high-priority STA message-pump thread
/// with a hidden HWND_MESSAGE sink (RIDEV_INPUTSINK).
///
/// Automatically detects 3D FPS cursor-lock (e.g. Counter-Strike 2 in exclusive/borderless fullscreen)
/// where GetCursorPos() is pinned to the screen center, and switches to hardware Raw Input relative-delta
/// integration so clicks map to real flick landing positions instead of a single center dot.
/// </summary>
public sealed class RawInputListener : IDisposable
{
    private const int WM_INPUT = 0x00FF;
    private const uint RIM_TYPEMOUSE = 0;
    private const ushort MOUSE_MOVE_ABSOLUTE = 0x0001;
    private const ushort RI_MOUSE_LEFT_BUTTON_DOWN = 0x0001;
    private const ushort RI_MOUSE_RIGHT_BUTTON_DOWN = 0x0004;
    private const ushort RI_MOUSE_MIDDLE_BUTTON_DOWN = 0x0010;
    private static readonly IntPtr HWND_MESSAGE = new(-3);

    private readonly ChannelWriter<RawInputSample> _writer;
    private readonly long _frequency = Stopwatch.Frequency;
    private readonly int _selfProcessId = Environment.ProcessId;

    // Dedicated STA Win32 message-pump thread so exclusive fullscreen DX/Vulkan games never stall WM_INPUT
    private Thread? _pumpThread;
    private Dispatcher? _pumpDispatcher;
    private HwndSource? _hwndSource;
    private readonly ManualResetEventSlim _pumpReady = new(false);

    private Guid _activeSessionId;
    private long _sessionStartTimestamp;
    private volatile bool _isRecording;

    // Foreground window tracking (ignoring our own app so Alt-Tabbing to click Stop preserves the game name/resolution)
    private IntPtr _lastHwnd;
    private string _lastAppName = "Desktop";
    private int _lastWidth = 1920;
    private int _lastHeight = 1080;
    private string _sessionGameName = "Desktop";
    private int _sessionGameWidth = 1920;
    private int _sessionGameHeight = 1080;
    private long _lastForegroundCheckTimestamp;

    // FPS Cursor-Lock auto-detection & Virtual Aim Reticle state
    private int _prevCursorX;
    private int _prevCursorY;
    private int _lockedMoveStreak;
    private int _unlockedMoveStreak;
    private volatile bool _isFpsCursorLocked;
    private double _virtualOffsetX;
    private double _virtualOffsetY;
    private long _lastMoveTimestamp;
    private double _fpsDeltaScale = 1.0;

    private long _totalEvents;
    private long _totalClicks;

    public bool IsRecording => _isRecording;
    public bool IsFpsCursorLocked => _isFpsCursorLocked;
    public long TotalEvents => Interlocked.Read(ref _totalEvents);
    public long TotalClicks => Interlocked.Read(ref _totalClicks);
    public string ActiveAppName => _sessionGameName;
    public int ActiveWindowWidth => _sessionGameWidth;
    public int ActiveWindowHeight => _sessionGameHeight;

    /// <summary>
    /// Multiplier applied to raw hardware (dx, dy) deltas in FPS cursor-locked mode
    /// so players at any DPI/sensitivity can calibrate how wide flicks spread on the heatmap.
    /// </summary>
    public double FpsDeltaScale
    {
        get => Volatile.Read(ref _fpsDeltaScale);
        set => Volatile.Write(ref _fpsDeltaScale, Math.Clamp(value, 0.2, 5.0));
    }

    public RawInputListener(ChannelWriter<RawInputSample> writer)
    {
        _writer = writer;
    }

    /// <summary>
    /// Starts the dedicated Raw Input message-pump thread and registers RIDEV_INPUTSINK for mouse hardware.
    /// </summary>
    public void Start(Guid sessionId)
    {
        if (_isRecording)
        {
            return;
        }

        _activeSessionId = sessionId;
        _sessionStartTimestamp = Stopwatch.GetTimestamp();
        _lastMoveTimestamp = _sessionStartTimestamp;
        _lastForegroundCheckTimestamp = 0;

        Interlocked.Exchange(ref _totalEvents, 0);
        Interlocked.Exchange(ref _totalClicks, 0);

        _lockedMoveStreak = 0;
        _unlockedMoveStreak = 0;
        _isFpsCursorLocked = false;
        _virtualOffsetX = 0;
        _virtualOffsetY = 0;
        _sessionGameName = "Desktop";
        _sessionGameWidth = 1920;
        _sessionGameHeight = 1080;

        EnsurePumpThreadRunning();

        Exception? startError = null;
        _pumpDispatcher!.Invoke(() =>
        {
            try
            {
                RegisterMouseDevice(enable: true);
                RefreshForegroundMetadata(out _, out _, out _);
                if (PInvoke.GetCursorPos(out var pt))
                {
                    _prevCursorX = pt.X;
                    _prevCursorY = pt.Y;
                }
                _isRecording = true;
            }
            catch (Exception ex)
            {
                startError = ex;
            }
        });

        if (startError is not null)
        {
            throw startError;
        }
    }

    public void Stop()
    {
        if (!_isRecording)
        {
            return;
        }

        _isRecording = false;
        _isFpsCursorLocked = false;

        if (_pumpDispatcher is not null && !_pumpDispatcher.HasShutdownStarted)
        {
            _pumpDispatcher.Invoke(() => RegisterMouseDevice(enable: false));
        }
    }

    private void EnsurePumpThreadRunning()
    {
        if (_pumpThread is not null && _pumpThread.IsAlive && _pumpDispatcher is not null)
        {
            return;
        }

        _pumpReady.Reset();
        _pumpThread = new Thread(PumpThreadMain)
        {
            Name = "AimTelemetry.RawInputPump",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _pumpThread.SetApartmentState(ApartmentState.STA);
        _pumpThread.Start();
        _pumpReady.Wait();
    }

    private void PumpThreadMain()
    {
        _pumpDispatcher = Dispatcher.CurrentDispatcher;

        var parameters = new HwndSourceParameters("AimTelemetryRawInputSink")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            WindowStyle = 0,
            ParentWindow = HWND_MESSAGE
        };

        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);
        _pumpReady.Set();

        Dispatcher.Run();

        _hwndSource.RemoveHook(WndProc);
        _hwndSource.Dispose();
        _hwndSource = null;
    }

    private unsafe void RegisterMouseDevice(bool enable)
    {
        if (_hwndSource is null)
        {
            return;
        }

        var device = new RAWINPUTDEVICE
        {
            usUsagePage = 0x01, // HID_USAGE_PAGE_GENERIC
            usUsage = 0x02,     // HID_USAGE_GENERIC_MOUSE
            dwFlags = enable ? RAWINPUTDEVICE_FLAGS.RIDEV_INPUTSINK : RAWINPUTDEVICE_FLAGS.RIDEV_REMOVE,
            hwndTarget = enable ? new HWND(_hwndSource.Handle) : HWND.Null
        };

        var ok = PInvoke.RegisterRawInputDevices(
            new ReadOnlySpan<RAWINPUTDEVICE>(in device),
            (uint)Marshal.SizeOf<RAWINPUTDEVICE>());

        if (enable && !ok)
        {
            var err = Marshal.GetLastWin32Error();
            throw new InvalidOperationException($"RegisterRawInputDevices failed with Win32 error {err}.");
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_INPUT && _isRecording)
        {
            ProcessRawInput(lParam);
        }

        return IntPtr.Zero;
    }

    private unsafe void ProcessRawInput(IntPtr hRawInput)
    {
        uint size = 0;
        var headerSize = (uint)sizeof(RAWINPUTHEADER);
        var rawHandle = new HRAWINPUT(hRawInput);

        if (PInvoke.GetRawInputData(rawHandle, RAW_INPUT_DATA_COMMAND_FLAGS.RID_INPUT, null, ref size, headerSize) != 0 || size == 0)
        {
            return;
        }

        Span<byte> buffer = size <= 128 ? stackalloc byte[(int)size] : new byte[size];

        if (PInvoke.GetRawInputData(rawHandle, RAW_INPUT_DATA_COMMAND_FLAGS.RID_INPUT, buffer, ref size, headerSize) != size)
        {
            return;
        }

        fixed (byte* pBuf = buffer)
        {
            ref readonly var raw = ref Unsafe.AsRef<RAWINPUT>(pBuf);
            if (raw.header.dwType != RIM_TYPEMOUSE)
            {
                return;
            }

            var mouse = raw.data.mouse;
            var isAbsolute = ((ushort)mouse.usFlags & MOUSE_MOVE_ABSOLUTE) != 0;
            var dx = isAbsolute ? 0 : mouse.lLastX;
            var dy = isAbsolute ? 0 : mouse.lLastY;
            var buttonFlags = mouse.Anonymous.Anonymous.usButtonFlags;

            var nowTs = Stopwatch.GetTimestamp();
            var timestampUs = ((nowTs - _sessionStartTimestamp) * 1_000_000L) / _frequency;

            // Refresh foreground app metadata at most every 200ms so we catch game launches & fullscreen switches
            if ((nowTs - _lastForegroundCheckTimestamp) > (_frequency / 5))
            {
                _lastForegroundCheckTimestamp = nowTs;
                RefreshForegroundMetadata(out _, out _, out _);
            }

            if (dx != 0 || dy != 0)
            {
                UpdateCursorLockAndVirtualAim(nowTs, dx, dy);

                var (moveNormX, moveNormY) = _isFpsCursorLocked
                    ? GetVirtualNormalizedPosition()
                    : (0.5, 0.5);

                _writer.TryWrite(new RawInputSample(
                    _activeSessionId,
                    timestampUs,
                    InputEventType.Move,
                    dx,
                    dy,
                    moveNormX,
                    moveNormY));
                Interlocked.Increment(ref _totalEvents);
            }

            if ((buttonFlags & RI_MOUSE_LEFT_BUTTON_DOWN) != 0)
            {
                EmitClick(timestampUs, InputEventType.LeftClick, dx, dy);
            }
            if ((buttonFlags & RI_MOUSE_RIGHT_BUTTON_DOWN) != 0)
            {
                EmitClick(timestampUs, InputEventType.RightClick, dx, dy);
            }
            if ((buttonFlags & RI_MOUSE_MIDDLE_BUTTON_DOWN) != 0)
            {
                EmitClick(timestampUs, InputEventType.MiddleClick, dx, dy);
            }
        }
    }

    /// <summary>
    /// Detects whether a 3D FPS game (like CS2) has locked the OS cursor to the screen center,
    /// and integrates raw hardware (dx, dy) deltas into a virtual aim position with idle recentering.
    /// </summary>
    private void UpdateCursorLockAndVirtualAim(long nowTs, int dx, int dy)
    {
        var elapsedSinceLastMoveMs = ((nowTs - _lastMoveTimestamp) * 1000.0) / _frequency;
        _lastMoveTimestamp = nowTs;

        // Smoothly recenter virtual aim reticle between engagements (after > 500ms pause)
        if (elapsedSinceLastMoveMs > 500.0)
        {
            _virtualOffsetX = 0;
            _virtualOffsetY = 0;
        }
        else if (elapsedSinceLastMoveMs > 120.0)
        {
            // Gentle exponential decay back toward crosshair center during slower pauses
            var decay = Math.Exp(-elapsedSinceLastMoveMs / 650.0);
            _virtualOffsetX *= decay;
            _virtualOffsetY *= decay;
        }

        // Check if OS cursor actually moved when raw hardware reported motion
        if (PInvoke.GetCursorPos(out var cursor))
        {
            var rawMag = Math.Abs(dx) + Math.Abs(dy);
            var osMag = Math.Abs(cursor.X - _prevCursorX) + Math.Abs(cursor.Y - _prevCursorY);
            _prevCursorX = cursor.X;
            _prevCursorY = cursor.Y;

            if (rawMag >= 3)
            {
                if (osMag <= 1)
                {
                    _lockedMoveStreak++;
                    _unlockedMoveStreak = 0;
                    if (_lockedMoveStreak >= 4)
                    {
                        _isFpsCursorLocked = true;
                    }
                }
                else
                {
                    _unlockedMoveStreak++;
                    _lockedMoveStreak = 0;
                    if (_unlockedMoveStreak >= 6)
                    {
                        _isFpsCursorLocked = false;
                        _virtualOffsetX = 0;
                        _virtualOffsetY = 0;
                    }
                }
            }
        }

        if (_isFpsCursorLocked)
        {
            var scale = FpsDeltaScale;
            var halfW = Math.Max(1, _lastWidth) / 2.0;
            var halfH = Math.Max(1, _lastHeight) / 2.0;

            _virtualOffsetX = Math.Clamp(_virtualOffsetX + (dx * scale), -halfW, halfW);
            _virtualOffsetY = Math.Clamp(_virtualOffsetY + (dy * scale), -halfH, halfH);
        }
    }

    private (double NormX, double NormY) GetVirtualNormalizedPosition()
    {
        var w = Math.Max(1, _lastWidth);
        var h = Math.Max(1, _lastHeight);
        var normX = Math.Clamp(0.5 + (_virtualOffsetX / w), 0.0, 1.0);
        var normY = Math.Clamp(0.5 + (_virtualOffsetY / h), 0.0, 1.0);
        return (normX, normY);
    }

    private void EmitClick(long timestampUs, InputEventType eventType, int dx, int dy)
    {
        RefreshForegroundMetadata(out var clientOrigin, out var width, out var height);

        var (normX, normY) = _isFpsCursorLocked
            ? GetVirtualNormalizedPosition()
            : GetCursorNormalizedPosition(clientOrigin, width, height);

        _writer.TryWrite(new RawInputSample(
            _activeSessionId,
            timestampUs,
            eventType,
            dx,
            dy,
            normX,
            normY));

        Interlocked.Increment(ref _totalEvents);
        Interlocked.Increment(ref _totalClicks);
    }

    private static (double NormX, double NormY) GetCursorNormalizedPosition(
        System.Drawing.Point clientOrigin,
        int width,
        int height)
    {
        if (!PInvoke.GetCursorPos(out var cursor) || width <= 0 || height <= 0)
        {
            return (0.5, 0.5);
        }

        var normX = Math.Clamp((double)(cursor.X - clientOrigin.X) / width, 0.0, 1.0);
        var normY = Math.Clamp((double)(cursor.Y - clientOrigin.Y) / height, 0.0, 1.0);
        return (normX, normY);
    }

    private unsafe void RefreshForegroundMetadata(out System.Drawing.Point clientOrigin, out int width, out int height)
    {
        clientOrigin = default;
        width = _lastWidth;
        height = _lastHeight;

        var fg = PInvoke.GetForegroundWindow();
        if (fg == HWND.Null)
        {
            return;
        }

        if (PInvoke.GetClientRect(fg, out var rect))
        {
            width = Math.Max(1, rect.right - rect.left);
            height = Math.Max(1, rect.bottom - rect.top);
            _lastWidth = width;
            _lastHeight = height;

            var pt = new System.Drawing.Point(rect.left, rect.top);
            if (PInvoke.ClientToScreen(fg, ref pt))
            {
                clientOrigin = pt;
            }
        }

        var fgPtr = (IntPtr)fg.Value;
        if (fgPtr != _lastHwnd)
        {
            _lastHwnd = fgPtr;
            uint pid = 0;
            PInvoke.GetWindowThreadProcessId(fg, &pid);
            if (pid != 0)
            {
                try
                {
                    using var proc = Process.GetProcessById((int)pid);
                    _lastAppName = proc.ProcessName;

                    // Preserve the actual game name & resolution instead of overwriting with AimTelemetry on Alt-Tab
                    if ((int)pid != _selfProcessId)
                    {
                        _sessionGameName = _lastAppName;
                        _sessionGameWidth = width;
                        _sessionGameHeight = height;
                    }
                }
                catch
                {
                    _lastAppName = "Unknown";
                }
            }
        }
        else if (_lastAppName == _sessionGameName)
        {
            _sessionGameWidth = width;
            _sessionGameHeight = height;
        }
    }

    public void Dispose()
    {
        Stop();
        if (_pumpDispatcher is not null && !_pumpDispatcher.HasShutdownStarted)
        {
            _pumpDispatcher.InvokeShutdown();
        }
        _pumpThread?.Join(TimeSpan.FromSeconds(1));
        _pumpReady.Dispose();
    }
}
