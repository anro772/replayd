using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows;
using Replayd.Services;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace Replayd;

public partial class App : System.Windows.Application
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int processId);
    private const int ATTACH_PARENT_PROCESS = -1;

    private const string MutexName = @"Local\Replayd.SingleInstance.v1";
    private const string ShowSignalName = @"Local\Replayd.Show.v1";

    private SettingsService _settings = null!;
    private ICaptureEngine _buffer = null!;
    private HotkeyService _hotkey = null!;
    private HotkeyService _fpsHotkey = null!;
    private MainWindow _window = null!;
    private Forms.NotifyIcon _tray = null!;
    private Forms.ToolStripMenuItem _armItem = null!;
    private Forms.ToolStripMenuItem _fpsItem = null!;

    // Created lazily on first enable — a user who never turns the counter on pays nothing for it.
    private FpsMeter? _fpsMeter;
    private FpsOverlayWindow? _fpsOverlay;

    private Mutex? _singleInstance;
    private EventWaitHandle? _showSignal;
    private RegisteredWaitHandle? _showRegistration;
    private bool _saving;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // FPS-counter service modes. This exe doubles as the elevated ETW host so the installer
        // doesn't have to ship a second self-contained binary; all three exit before any UI exists.
        //   --fps-service             run as the Windows service (SCM launches this)
        //   --fps-console             run the service body in the foreground (elevated shell, for testing)
        //   --install-fps-service     register + start the service (needs elevation)
        //   --uninstall-fps-service   stop + remove it
        if (e.Args.Any(a => a.Equals("--fps-service", StringComparison.OrdinalIgnoreCase)))
        {
            System.ServiceProcess.ServiceBase.Run(new Services.Fps.FpsService());
            Shutdown();
            return;
        }
        if (e.Args.Any(a => a.Equals("--fps-console", StringComparison.OrdinalIgnoreCase)))
        {
            AttachConsole(ATTACH_PARENT_PROCESS);   // WinExe has no console of its own
            Shutdown(Services.Fps.FpsService.RunConsole());
            return;
        }
        if (e.Args.Any(a => a.Equals("--install-fps-service", StringComparison.OrdinalIgnoreCase)))
        {
            int rc = Services.Fps.FpsService.Install(Environment.ProcessPath ?? "");
            Shutdown(rc);
            return;
        }
        if (e.Args.Any(a => a.Equals("--uninstall-fps-service", StringComparison.OrdinalIgnoreCase)))
        {
            Services.Fps.FpsService.Uninstall();
            Shutdown();
            return;
        }

        // Dev hooks (Stage 2 correctness gates), result written to %TEMP%\replayd_captest.log:
        //   --wgctest  <png>          capture one WGC frame → PNG
        //   --scaletest <raw> <w> <h> capture → GPU scale to NV12 → raw file
        int gi = Array.FindIndex(e.Args, a => a.Equals("--wgctest", StringComparison.OrdinalIgnoreCase));
        int si = Array.FindIndex(e.Args, a => a.Equals("--scaletest", StringComparison.OrdinalIgnoreCase));
        int ni = Array.FindIndex(e.Args, a => a.Equals("--nativetest", StringComparison.OrdinalIgnoreCase));
        if (gi >= 0 || si >= 0 || ni >= 0)
        {
            string log = Path.Combine(Path.GetTempPath(), "replayd_captest.log");
            string result;
            try
            {
                if (gi >= 0) result = Services.Capture.CaptureTests.GrabFrame(e.Args[gi + 1]);
                else if (si >= 0) result = Services.Capture.CaptureTests.ScaleToNv12(e.Args[si + 1], int.Parse(e.Args[si + 2]), int.Parse(e.Args[si + 3]));
                else result = Services.Capture.CaptureTests.NativeRun(int.Parse(e.Args[ni + 1]));
            }
            catch (Exception ex) { result = "HOOK-EX " + ex; }
            try { File.WriteAllText(log, result); } catch { }
            Shutdown();
            return;
        }

        _singleInstance = new Mutex(initiallyOwned: true, MutexName, out bool isNewInstance);
        if (!isNewInstance)
        {
            try
            {
                if (EventWaitHandle.TryOpenExisting(ShowSignalName, out var existing))
                {
                    existing.Set();
                    existing.Dispose();
                }
            }
            catch { /* best effort */ }
            Shutdown();
            return;
        }

        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignalName);
        _showRegistration = ThreadPool.RegisterWaitForSingleObject(
            _showSignal, (_, _) => Dispatcher.Invoke(ShowWindow), null, Timeout.Infinite, executeOnlyOnce: false);

        bool startMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

        _settings = new SettingsService();
        _settings.Load();

        if (FfmpegLocator.Resolve() is null)
        {
            System.Windows.MessageBox.Show(
                "Couldn't find ffmpeg.\n\n" +
                "Replayd needs an AMF-enabled ffmpeg.exe. Install one (winget install Gyan.FFmpeg) " +
                "or drop ffmpeg.exe into a \"ffmpeg\" folder next to Replayd.exe, then relaunch.",
                "Replayd", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
            return;
        }

        _buffer = MakeEngine();
        _buffer.StateChanged += OnEngineStateChanged;

        _hotkey = new HotkeyService();
        _hotkey.Pressed += () => Dispatcher.Invoke(SaveClip);
        _hotkey.Register(_settings.Settings.HotkeyMods, _settings.Settings.HotkeyVk);

        _fpsHotkey = new HotkeyService(0xB0B1);
        _fpsHotkey.Pressed += () => Dispatcher.Invoke(ToggleFpsOverlay);
        _fpsHotkey.Register(_settings.Settings.FpsHotkeyMods, _settings.Settings.FpsHotkeyVk);

        _window = new MainWindow(_settings, _buffer, SaveClip, _hotkey, RebuildEngine, _fpsHotkey, ToggleFpsOverlay);
        SetupTray();

        if (_settings.Settings.StartBufferOnLaunch)
            _buffer.Start();

        OnBufferStateChanged();
        ApplyFpsOverlay();

        if (!startMinimized)
            _window.Show();
    }

    private ICaptureEngine MakeEngine() =>
        _settings.Settings.CaptureEngine == "native"
            ? new Services.Capture.NativeBufferEngine(_settings)
            : new BufferEngine(_settings);

    private void OnEngineStateChanged() => Dispatcher.Invoke(OnBufferStateChanged);

    /// <summary>Swap the capture engine (e.g. ffmpeg ↔ native WGC) when the setting changes.</summary>
    public void RebuildEngine()
    {
        bool wasRunning = _buffer.IsRunning;
        _buffer.StateChanged -= OnEngineStateChanged;
        try { _buffer.Stop(); } catch { }
        try { _buffer.Dispose(); } catch { }

        _buffer = MakeEngine();
        _buffer.StateChanged += OnEngineStateChanged;
        _window.SetEngine(_buffer);
        if (wasRunning) _buffer.Start();
        OnBufferStateChanged();
    }

    private void SetupTray()
    {
        _tray = new Forms.NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Visible = true,
            Text = "Replayd",
        };

        var menu = new Forms.ContextMenuStrip();
        _armItem = new Forms.ToolStripMenuItem("Arm buffer", null, (_, _) => ToggleBuffer());
        menu.Items.Add(_armItem);
        menu.Items.Add("Save clip now", null, (_, _) => SaveClip());
        menu.Items.Add(new Forms.ToolStripSeparator());
        _fpsItem = new Forms.ToolStripMenuItem("FPS overlay", null, (_, _) => ToggleFpsOverlay())
        {
            CheckOnClick = false,
            Checked = _settings.Settings.FpsOverlayEnabled,
        };
        menu.Items.Add(_fpsItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Open clips folder", null, (_, _) => OpenClipsFolder());
        menu.Items.Add("Open Replayd", null, (_, _) => ShowWindow());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitApp());
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => ShowWindow();
    }

    private static Drawing.Icon LoadTrayIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/icon.ico");
            var stream = GetResourceStream(uri)?.Stream;
            if (stream is not null)
                return new Drawing.Icon(stream);
        }
        catch { /* fall through */ }
        return Drawing.SystemIcons.Application;
    }

    private void ToggleBuffer()
    {
        if (_buffer.IsRunning) _buffer.Stop();
        else _buffer.Start();
        OnBufferStateChanged();
    }

    // ---------------- fps overlay ----------------

    /// <summary>Flip the counter on/off and remember the choice. Bound to the overlay hotkey, the
    /// tray item and the main-window checkbox.</summary>
    public void ToggleFpsOverlay()
    {
        _settings.Settings.FpsOverlayEnabled = !_settings.Settings.FpsOverlayEnabled;
        _settings.Save();
        ApplyFpsOverlay();
    }

    /// <summary>Brings the meter/overlay in line with the current setting.</summary>
    private void ApplyFpsOverlay()
    {
        bool on = _settings.Settings.FpsOverlayEnabled;

        if (on)
        {
            if (_fpsOverlay is null)
            {
                _fpsOverlay = new FpsOverlayWindow();
                // Realise the HWND without showing it, so the ex-styles and the capture-exclusion
                // flag are in place and we can position it before its first Show (no corner flash).
                new System.Windows.Interop.WindowInteropHelper(_fpsOverlay).EnsureHandle();
                _fpsMeter = new FpsMeter();
                _fpsMeter.Updated += OnFpsUpdated;
                _fpsMeter.ActiveChanged += OnFpsActiveChanged;
            }
            _fpsMeter!.Start();
        }
        else
        {
            _fpsMeter?.Stop();      // also tears down the capture session
            _fpsOverlay?.Hide();
        }

        if (_fpsItem is not null) _fpsItem.Checked = on;
        _window?.ReflectFpsOverlayState(on);
    }

    // Both handlers arrive on the UI thread — FpsMeter is driven by a DispatcherTimer.
    private void OnFpsUpdated(int fps)
    {
        _fpsOverlay?.SetFps(fps);
        _fpsOverlay?.Reposition();   // stay on top of games that raise themselves
    }

    private void OnFpsActiveChanged(bool active, FpsMeter.RECT monitor)
    {
        if (_fpsOverlay is null) return;
        if (active)
        {
            _fpsOverlay.MoveToMonitor(monitor);
            _fpsOverlay.Show();
            _fpsOverlay.Reposition();   // WPF re-applies its own Left/Top on Show; win that race
        }
        else
        {
            _fpsOverlay.Hide();
        }
    }

    private void OnBufferStateChanged()
    {
        bool on = _buffer.IsRunning;
        _armItem.Text = on ? "Disarm buffer" : "Arm buffer";
        _tray.Text = on ? $"Replayd — holding last {_settings.Settings.BufferSeconds}s" : "Replayd — standby";
        _window?.ReflectBufferState();
    }

    private async void SaveClip()
    {
        if (_saving) return;
        if (!_buffer.IsRunning)
        {
            _tray.ShowBalloonTip(2500, "Replayd", "Buffer is off — arm it first to save clips.", Forms.ToolTipIcon.Warning);
            return;
        }

        _saving = true;
        _window?.PulseCapture();
        try
        {
            var path = await ClipSaver.SaveAsync(_settings);
            if (path is not null)
            {
                _tray.ShowBalloonTip(2500, "Clip saved", Path.GetFileName(path), Forms.ToolTipIcon.Info);
                _window?.ShowLastClip(path);
            }
            else
            {
                _tray.ShowBalloonTip(2500, "Replayd", "Nothing buffered yet — give it a few seconds.", Forms.ToolTipIcon.Warning);
            }
        }
        catch (Exception ex)
        {
            _tray.ShowBalloonTip(3000, "Replayd — clip failed", ex.Message, Forms.ToolTipIcon.Error);
        }
        finally
        {
            _saving = false;
        }
    }

    private void OpenClipsFolder()
    {
        try
        {
            Directory.CreateDirectory(_settings.ResolvedOutputDir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_settings.ResolvedOutputDir}\"") { UseShellExecute = true });
        }
        catch { /* best effort */ }
    }

    private void ShowWindow()
    {
        if (_window is null) return;
        _window.Show();
        _window.WindowState = WindowState.Normal;
        _window.Activate();
        _window.Topmost = true;
        _window.Topmost = false;
    }

    public void ExitApp()
    {
        _window?.PersistWindowBounds();
        _buffer?.Stop();
        _settings.Save();

        _hotkey?.Dispose();
        _fpsHotkey?.Dispose();
        _fpsMeter?.Dispose();
        try { _fpsOverlay?.Close(); } catch { }
        _buffer?.Dispose();

        if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.Dispose();
        }

        _showRegistration?.Unregister(null);
        _showSignal?.Dispose();
        try { _singleInstance?.ReleaseMutex(); } catch { }
        _singleInstance?.Dispose();

        Shutdown();
    }
}
