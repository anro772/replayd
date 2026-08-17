using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Threading;
using Replayd.Services.Fps;

namespace Replayd.Services;

/// <summary>
/// Client half of the FPS counter. Decides *which* process to measure — the service runs in session 0
/// and can't see the user's foreground window — then reports the rate the service sends back.
///
/// The measurement itself is ETW present-counting in <see cref="FpsService"/>, so the reading is the
/// game's true render rate and is not capped by the monitor's refresh rate.
/// </summary>
public sealed class FpsMeter : IDisposable
{
    private const int TickMs = 500;

    // ---- interop ----
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, char[] buf, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO info);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor, rcWork;
        public uint dwFlags;
    }

    private const uint MONITOR_DEFAULTTONEAREST = 2;

    // ---- state ----
    private readonly DispatcherTimer _timer;
    private NamedPipeClientStream? _pipe;
    private StreamWriter? _tx;
    private Thread? _rx;
    private int _targetPid;
    private int _lastSentPid = -1;
    private bool _active;

    /// <summary>False when the FPS service isn't installed or running; the overlay stays dark.</summary>
    public bool ServiceAvailable { get; private set; }

    /// <summary>Fires once a second with the foreground game's frame rate (see FpsIpc.PublishMs).</summary>
    public event Action<int>? Updated;

    /// <summary>Fires when a fullscreen app takes/loses the foreground; the rect is its monitor, in physical pixels.</summary>
    public event Action<bool, RECT>? ActiveChanged;

    public FpsMeter()
    {
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(TickMs) };
        _timer.Tick += (_, _) => Tick();
    }

    public bool IsRunning => _timer.IsEnabled;

    public void Start()
    {
        if (_timer.IsEnabled) return;
        TryConnect();
        _timer.Start();
        Tick();
    }

    public void Stop()
    {
        _timer.Stop();
        // Tell the service to measure nothing, but KEEP the pipe open. Tearing it down and rebuilding
        // it on the next toggle is what raced the service's accept loop and made the overlay vanish
        // until a restart. The connection is opened once and lives until Dispose (app exit).
        SendPid(0);
        if (_active)
        {
            _active = false;
            ActiveChanged?.Invoke(false, default);
        }
    }

    // ---------------- connection ----------------

    private void TryConnect()
    {
        if (_pipe is { IsConnected: true }) return;
        Disconnect();
        try
        {
            var pipe = new NamedPipeClientStream(".", FpsIpc.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(300);   // service is local and already running, or it isn't there at all
            _pipe = pipe;
            _tx = new StreamWriter(pipe, new UTF8Encoding(false), 256, leaveOpen: true) { AutoFlush = true };
            _lastSentPid = -1;
            ServiceAvailable = true;

            // Hand the loop its own pipe rather than letting it re-read the field: a reconnect can
            // swap _pipe underneath a still-running loop, which then reads the wrong stream.
            var reader = new StreamReader(pipe, Encoding.UTF8, false, 256, leaveOpen: true);
            _rx = new Thread(() => ReceiveLoop(reader)) { IsBackground = true, Name = "replayd-fps-rx" };
            _rx.Start();
        }
        catch
        {
            ServiceAvailable = false;
            Disconnect();
        }
    }

    private void ReceiveLoop(StreamReader reader)
    {
        try
        {
            // No shared stop flag: this reader owns its stream, so disposing the pipe ends the loop.
            while (reader.ReadLine() is { } line)
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 3 || parts[0] != "FPS") continue;
                if (!int.TryParse(parts[1], out int pid) || !int.TryParse(parts[2], out int fps)) continue;
                // Ignore samples for a process we've already navigated away from.
                if (pid != Volatile.Read(ref _targetPid) || pid == 0) continue;

                // Arrives on this background thread; the overlay is WPF, so hop to the UI thread.
                _timer.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    if (_active) Updated?.Invoke(fps);
                }));
            }
        }
        catch { /* pipe closed; the tick loop will reconnect */ }
    }

    private void SendPid(int pid)
    {
        if (pid == _lastSentPid) return;
        try
        {
            _tx?.WriteLine($"PID {pid}");
            _lastSentPid = pid;
        }
        catch
        {
            ServiceAvailable = false;
            Disconnect();
        }
    }

    private void Disconnect()
    {
        try { _tx?.Dispose(); } catch { }
        try { _pipe?.Dispose(); } catch { }
        _tx = null;
        _pipe = null;
        _rx = null;
    }

    // ---------------- the 500 ms loop ----------------

    private void Tick()
    {
        if (!TryGetFullscreenTarget(out IntPtr hmon, out RECT bounds, out int pid))
        {
            Volatile.Write(ref _targetPid, 0);
            SendPid(0);
            if (_active) { _active = false; ActiveChanged?.Invoke(false, default); }
            return;
        }

        if (_pipe is not { IsConnected: true }) TryConnect();
        if (!ServiceAvailable) return;   // nothing to show without the service

        Volatile.Write(ref _targetPid, pid);
        SendPid(pid);

        if (!_active)
        {
            _active = true;
            ActiveChanged?.Invoke(true, bounds);
        }
    }

    /// <summary>
    /// True when the foreground window covers its whole monitor — a fullscreen or borderless game
    /// rather than the desktop or an ordinary window.
    /// </summary>
    private static bool TryGetFullscreenTarget(out IntPtr hmon, out RECT bounds, out int pid)
    {
        hmon = IntPtr.Zero;
        bounds = default;
        pid = 0;

        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;

        // The desktop and the shell are technically "fullscreen"; they aren't games.
        var cls = new char[64];
        int n = GetClassName(fg, cls, cls.Length);
        if (n > 0)
        {
            var name = new string(cls, 0, n);
            if (name is "Progman" or "WorkerW" or "Shell_TrayWnd") return false;
        }

        if (!GetWindowRect(fg, out RECT win)) return false;

        hmon = MonitorFromWindow(fg, MONITOR_DEFAULTTONEAREST);
        if (hmon == IntPtr.Zero) return false;

        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfoW(hmon, ref mi)) return false;

        bool fullscreen = win.Left <= mi.rcMonitor.Left && win.Top <= mi.rcMonitor.Top
                       && win.Right >= mi.rcMonitor.Right && win.Bottom >= mi.rcMonitor.Bottom;
        if (!fullscreen) return false;

        GetWindowThreadProcessId(fg, out uint p);
        pid = (int)p;
        bounds = mi.rcMonitor;
        return pid > 0;
    }

    public void Dispose()
    {
        Stop();
        Disconnect();
    }
}
