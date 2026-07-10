using System.Diagnostics;
using System.IO;

namespace Replayd.Services;

/// <summary>
/// Owns the long-lived ffmpeg process that continuously captures the screen (ddagrab -> AMF AV1)
/// and desktop+mic audio (from <see cref="AudioMixer"/>) into a rotating segment ring on disk.
/// The ring is the buffer; <see cref="ClipSaver"/> turns the newest segments into a clip.
/// </summary>
public sealed class BufferEngine : ICaptureEngine
{
    private readonly SettingsService _settings;
    private readonly JobObject _job = new();
    private Process? _proc;
    private AudioMixer? _mixer;
    private volatile bool _wantRunning;
    private readonly object _gate = new();
    private DateTime _lastStart = DateTime.MinValue;
    private int _restartCount;

    public BufferEngine(SettingsService settings) => _settings = settings;

    /// <summary>Raised (on a background thread) whenever the running state changes.</summary>
    public event Action? StateChanged;

    public bool IsRunning => _wantRunning;

    /// <summary>Segment naming used by the ring; ClipSaver reads the same pattern.</summary>
    public const string SegmentGlob = "seg_*.mp4";
    public const string SegmentPattern = "seg_%05d.mp4";

    public void Start()
    {
        lock (_gate)
        {
            if (_wantRunning) return;
            _wantRunning = true;
            _restartCount = 0;
            LaunchLocked();
        }
        StateChanged?.Invoke();
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (!_wantRunning && _proc is null) return;
            _wantRunning = false;
            TeardownLocked();
        }
        StateChanged?.Invoke();
    }

    private void LaunchLocked()
    {
        var s = _settings.Settings;
        var bufferDir = _settings.ResolvedBufferDir;
        Directory.CreateDirectory(bufferDir);
        ClearSegments(bufferDir);

        var exe = FfmpegLocator.Resolve()
                  ?? throw new InvalidOperationException("ffmpeg not found.");

        // Bring up audio first so we know whether to add the audio input.
        _mixer = new AudioMixer(s.MicDeviceId, s.DesktopGain, s.MicGain);
        bool audioOk = _mixer.Initialize();

        var args = BuildArgs(s, bufferDir, audioOk);
        var psi = FfmpegLocator.StartInfo(exe, args, redirectStdin: audioOk);

        _proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _proc.Exited += OnProcExited;
        _proc.Start();

        // Tie ffmpeg's lifetime to ours: if Replayd dies for any reason, the job handle closes
        // and Windows terminates ffmpeg — no orphaned capture left recording the screen.
        try { _job.Assign(_proc.Handle); } catch { }

        // Gaming-first: let the game's threads win the CPU. ffmpeg's CPU work is light (mux/handoff;
        // the encode is on the GPU), so BelowNormal never starves capture but yields under load.
        try { _proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }

        // Drain stderr so ffmpeg never blocks on a full pipe.
        _ = Task.Run(() => DrainStdErr(_proc));

        if (audioOk)
            _mixer.Start(_proc.StandardInput.BaseStream);
        else
            _mixer.Dispose();

        _lastStart = DateTime.UtcNow;
    }

    private void TeardownLocked()
    {
        try { _mixer?.Stop(); } catch { }
        _mixer?.Dispose();
        _mixer = null;

        var p = _proc;
        _proc = null;
        if (p is not null)
        {
            p.Exited -= OnProcExited;
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            try { p.Dispose(); } catch { }
        }
    }

    private void OnProcExited(object? sender, EventArgs e)
    {
        lock (_gate)
        {
            if (!_wantRunning) return; // intentional stop

            // ffmpeg died unexpectedly — restart with light backoff to avoid a hot loop.
            TeardownLocked();
            bool quickCrash = DateTime.UtcNow - _lastStart < TimeSpan.FromSeconds(5);
            _restartCount = quickCrash ? _restartCount + 1 : 0;
            if (_restartCount > 5)
            {
                _wantRunning = false;
                StateChanged?.Invoke();
                return;
            }
            try { Thread.Sleep(quickCrash ? 1500 : 200); } catch { }
            if (_wantRunning) LaunchLocked();
        }
    }

    private static IEnumerable<string> BuildArgs(AppSettings s, string bufferDir, bool audioOk)
    {
        int seg = Math.Clamp(s.SegmentSeconds, 1, 10);
        int wrap = (int)Math.Ceiling((double)Math.Max(s.BufferSeconds, seg) / seg) + 3;
        var profile = EncoderProfile.For(s);

        yield return "-hide_banner";
        yield return "-loglevel"; yield return "error";

        if (audioOk)
        {
            yield return "-f"; yield return "s16le";
            yield return "-ar"; yield return "48000";
            yield return "-ac"; yield return "2";
            yield return "-i"; yield return "pipe:0";
        }

        yield return "-filter_complex"; yield return profile.VideoFilter(s);

        yield return "-map"; yield return "[v]";
        foreach (var a in profile.VideoCodecArgs(s)) yield return a;

        if (audioOk)
        {
            yield return "-map"; yield return "0:a";
            yield return "-c:a"; yield return "aac";
            yield return "-b:a"; yield return "160k";
        }

        yield return "-f"; yield return "segment";
        yield return "-segment_time"; yield return seg.ToString();
        yield return "-segment_wrap"; yield return wrap.ToString();
        yield return "-reset_timestamps"; yield return "1";
        yield return "-segment_format"; yield return "mp4";
        yield return "-y";
        yield return Path.Combine(bufferDir, SegmentPattern);
    }

    private static void ClearSegments(string dir)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, SegmentGlob))
            {
                try { File.Delete(f); } catch { }
            }
        }
        catch { }
    }

    private static void DrainStdErr(Process p)
    {
        try
        {
            var sr = p.StandardError;
            while (sr.ReadLine() is { } line)
                Debug.WriteLine("[ffmpeg] " + line);
        }
        catch { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _wantRunning = false;
            TeardownLocked();
        }
        _job.Dispose();
    }
}
