using System.IO;
using System.Text.Json;

namespace Replayd.Services;

/// <summary>Persisted app state for the replay buffer. Saved to %APPDATA%\Replayd\settings.json.</summary>
public sealed class AppSettings
{
    // --- lifecycle ---
    public bool RunOnStartup { get; set; }
    /// <summary>Arm the buffer automatically when the app launches.</summary>
    public bool StartBufferOnLaunch { get; set; } = true;

    // --- capture / encode ---
    /// <summary>How many seconds the rolling buffer keeps.</summary>
    public int BufferSeconds { get; set; } = 30;
    /// <summary>Segment length of the ring (smaller = tighter clip tail, more files).</summary>
    public int SegmentSeconds { get; set; } = 2;
    public int Fps { get; set; } = 60;
    /// <summary>Average VBR video bitrate in Mbps.</summary>
    public int BitrateMbps { get; set; } = 15;
    /// <summary>"native" | "1080p" | "720p". Native is fully GPU on AMD and color-correct; the scaled
    /// options do a color-correct CPU downscale (a little more CPU).</summary>
    public string Resolution { get; set; } = "native";

    /// <summary>Video encoder preference: "auto" | "av1" | "hevc" | "h264" (mapped to the GPU's encoder).</summary>
    public string Encoder { get; set; } = "auto";

    /// <summary>Capture engine: "ffmpeg" (ddagrab/Desktop Duplication) | "native" (WGC → GPU scale).</summary>
    public string CaptureEngine { get; set; } = "ffmpeg";
    /// <summary>ddagrab output index (which monitor).</summary>
    public int MonitorIndex { get; set; } = 0;

    // --- audio ---
    /// <summary>WASAPI capture device id for the mic; null = system default, "" = no mic.</summary>
    public string? MicDeviceId { get; set; } = null;
    /// <summary>Linear gain applied to desktop (loopback) audio.</summary>
    public double DesktopGain { get; set; } = 1.0;
    /// <summary>Linear gain applied to microphone audio.</summary>
    public double MicGain { get; set; } = 1.0;

    // --- paths ---
    /// <summary>Where saved clips go. Empty = default (Videos\Replayd).</summary>
    public string OutputDir { get; set; } = "";
    /// <summary>Ring-buffer scratch dir. Empty = default (LocalAppData\Replayd\buffer).</summary>
    public string BufferDir { get; set; } = "";

    // --- hotkey (Win32 modifier flags + virtual key) ---
    /// <summary>MOD_ALT=1, MOD_CONTROL=2, MOD_SHIFT=4, MOD_WIN=8 (combinable).</summary>
    public uint HotkeyMods { get; set; } = 0x0002 | 0x0001; // Ctrl + Alt
    /// <summary>Virtual-key code. Default VK_F10 (0x79).</summary>
    public uint HotkeyVk { get; set; } = 0x79;

    // --- fps overlay ---
    /// <summary>Whether the in-game FPS counter is armed (remembered across restarts).</summary>
    public bool FpsOverlayEnabled { get; set; }
    /// <summary>Modifier flags for the overlay toggle. Default none.</summary>
    public uint FpsHotkeyMods { get; set; } = 0;
    /// <summary>Virtual-key code for the overlay toggle. Default VK_MULTIPLY (numpad *).</summary>
    public uint FpsHotkeyVk { get; set; } = 0x6A;

    // --- window bounds ---
    public double? WinWidth { get; set; }
    public double? WinHeight { get; set; }
    public double? WinLeft { get; set; }
    public double? WinTop { get; set; }
}

/// <summary>Loads/saves <see cref="AppSettings"/> to %APPDATA%\Replayd\settings.json.</summary>
public sealed class SettingsService
{
    private static readonly string Dir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Replayd");

    private static readonly string FilePath = Path.Combine(Dir, "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public AppSettings Settings { get; private set; } = new();

    public void Load()
    {
        try
        {
            if (File.Exists(FilePath))
                Settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch
        {
            Settings = new AppSettings(); // corrupt file -> start fresh
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(Settings, JsonOptions));
        }
        catch
        {
            // best-effort; ignore disk errors
        }
    }

    /// <summary>Resolved clip output directory (default: Videos\Replayd).</summary>
    public string ResolvedOutputDir =>
        string.IsNullOrWhiteSpace(Settings.OutputDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Replayd")
            : Settings.OutputDir;

    /// <summary>Resolved ring-buffer directory (default: LocalAppData\Replayd\buffer).</summary>
    public string ResolvedBufferDir =>
        string.IsNullOrWhiteSpace(Settings.BufferDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Replayd", "buffer")
            : Settings.BufferDir;
}
