using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace Replayd.Services;

/// <summary>
/// Registers a system-wide hotkey via a message-only window, so the "save clip" key works while
/// a game has focus and Replayd is hidden in the tray.
/// </summary>
public sealed class HotkeyService : IDisposable
{
    public const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_WIN = 0x8;
    private const uint MOD_NOREPEAT = 0x4000;
    private const int WM_HOTKEY = 0x0312;

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly int _id;
    private HwndSource? _src;
    private bool _registered;

    /// <summary>Each instance owns one binding; give every instance a distinct id.</summary>
    public HotkeyService(int id = 0xB0B0) => _id = id;

    /// <summary>Raised when the hotkey fires.</summary>
    public event Action? Pressed;

    private HwndSource Source
    {
        get
        {
            if (_src is null)
            {
                var p = new HwndSourceParameters($"replayd-hotkey-{_id:X}")
                {
                    Width = 0,
                    Height = 0,
                    ParentWindow = new IntPtr(-3), // HWND_MESSAGE
                };
                _src = new HwndSource(p);
                _src.AddHook(WndProc);
            }
            return _src;
        }
    }

    /// <summary>(Re)registers the hotkey. Returns false if the combo is unavailable (e.g. taken).</summary>
    public bool Register(uint mods, uint vk)
    {
        var hwnd = Source.Handle;
        if (_registered) { UnregisterHotKey(hwnd, _id); _registered = false; }
        if (vk == 0) return false;
        _registered = RegisterHotKey(hwnd, _id, mods | MOD_NOREPEAT, vk);
        return _registered;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == _id)
        {
            Pressed?.Invoke();
            handled = true;
        }
        return IntPtr.Zero;
    }

    /// <summary>Human-readable label like "Ctrl + Alt + F10".</summary>
    public static string Format(uint mods, uint vk)
    {
        var parts = new List<string>();
        if ((mods & MOD_CONTROL) != 0) parts.Add("Ctrl");
        if ((mods & MOD_ALT) != 0) parts.Add("Alt");
        if ((mods & MOD_SHIFT) != 0) parts.Add("Shift");
        if ((mods & MOD_WIN) != 0) parts.Add("Win");
        parts.Add(KeyName(vk));
        return string.Join(" + ", parts);
    }

    /// <summary>Friendly key name; the numpad keys get symbols instead of WPF's "Multiply"/"Add"/etc.</summary>
    private static string KeyName(uint vk)
    {
        switch (vk)
        {
            case 0x6A: return "Numpad *";
            case 0x6B: return "Numpad +";
            case 0x6D: return "Numpad −";
            case 0x6E: return "Numpad .";
            case 0x6F: return "Numpad /";
            case >= 0x60 and <= 0x69: return $"Numpad {vk - 0x60}";
        }
        var key = KeyInterop.KeyFromVirtualKey((int)vk);
        return key == Key.None ? $"0x{vk:X}" : key.ToString();
    }

    /// <summary>Converts a WPF key event into (modifier flags, virtual key). Returns false for modifier-only.</summary>
    public static bool FromKeyEvent(System.Windows.Input.KeyEventArgs e, out uint mods, out uint vk)
    {
        mods = 0; vk = 0;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            return false;

        var m = Keyboard.Modifiers;
        if ((m & ModifierKeys.Control) != 0) mods |= MOD_CONTROL;
        if ((m & ModifierKeys.Alt) != 0) mods |= MOD_ALT;
        if ((m & ModifierKeys.Shift) != 0) mods |= MOD_SHIFT;
        if ((m & ModifierKeys.Windows) != 0) mods |= MOD_WIN;
        vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        return vk != 0;
    }

    public void Dispose()
    {
        try
        {
            if (_src is not null)
            {
                if (_registered) UnregisterHotKey(_src.Handle, _id);
                _src.RemoveHook(WndProc);
                _src.Dispose();
            }
        }
        catch { }
        _registered = false;
        _src = null;
    }
}
