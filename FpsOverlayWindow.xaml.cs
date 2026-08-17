using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Replayd.Services;

namespace Replayd;

/// <summary>
/// The in-game FPS readout: a borderless, click-through, always-on-top window parked in the top-left
/// corner of the active monitor. It is excluded from screen capture, so it never ends up baked into
/// a saved clip.
/// </summary>
public partial class FpsOverlayWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x20;
    private const int WS_EX_TOOLWINDOW = 0x80;
    private const int WS_EX_NOACTIVATE = 0x8000000;

    private const uint SWP_NOSIZE = 0x1, SWP_NOACTIVATE = 0x10;
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    /// <summary>Visible on screen, invisible to WGC / Desktop Duplication (Win10 2004+).</summary>
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;

    /// <summary>Gap from the monitor's top-left corner, in physical pixels.</summary>
    private const int EdgeGap = 14;

    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hWnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hWnd, int index, int value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint affinity);

    private FpsMeter.RECT _monitor;

    public FpsOverlayWindow() => InitializeComponent();

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;

        // Click-through, never focusable, never in Alt-Tab.
        int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);

        // Without this the counter is recorded into every clip, since both capture engines grab the
        // whole monitor. Best-effort: older builds just ignore it.
        try { SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE); } catch { }
    }

    /// <summary>Park the overlay in the top-left of the given monitor (physical pixels).</summary>
    public void MoveToMonitor(FpsMeter.RECT monitor)
    {
        _monitor = monitor;
        Reposition();
    }

    /// <summary>Re-assert position and z-order; games that raise themselves topmost would bury us otherwise.</summary>
    public void Reposition()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        SetWindowPos(hwnd, HWND_TOPMOST, _monitor.Left + EdgeGap, _monitor.Top + EdgeGap, 0, 0,
            SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public void SetFps(int fps) => FpsText.Text = fps.ToString();
}
