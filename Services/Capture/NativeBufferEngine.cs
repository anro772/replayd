using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using Vortice.Direct3D11;

namespace Replayd.Services.Capture;

/// <summary>
/// Native capture engine: WGC capture → D3D11 Video Processor (GPU scale + NV12) → NV12 download →
/// ffmpeg (raw video on stdin) → the same segment ring / ClipSaver as <see cref="BufferEngine"/>.
/// WGC (vs ddagrab's Desktop Duplication) is the part that can keep the game's Independent Flip and
/// cut the in-game FPS hit. Mirrors BufferEngine's Start/Stop/IsRunning/StateChanged.
/// </summary>
public sealed class NativeBufferEngine : ICaptureEngine
{
    private readonly SettingsService _settings;
    private readonly JobObject _job = new();
    private volatile bool _wantRunning;
    private readonly object _gate = new();

    private Process? _proc;
    private WgcCapture? _capture;
    private GpuScaler? _scaler;
    private Thread? _loop;
    private AudioMixer? _mixer;
    private NamedPipeServerStream? _audioPipe;
    private const string AudioPipeName = "replayd_wgc_audio";

    public NativeBufferEngine(SettingsService settings) => _settings = settings;

    public event Action? StateChanged;
    public bool IsRunning => _wantRunning;

    public void Start()
    {
        lock (_gate)
        {
            if (_wantRunning) return;
            _wantRunning = true;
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

    private (int w, int h) TargetDims(int capW, int capH) => _settings.Settings.Resolution switch
    {
        "1080p" => (1920, 1080),
        "720p" => (1280, 720),
        _ => (capW, capH),
    };

    private void LaunchLocked()
    {
        var s = _settings.Settings;
        var bufferDir = _settings.ResolvedBufferDir;
        Directory.CreateDirectory(bufferDir);
        foreach (var f in Directory.EnumerateFiles(bufferDir, BufferEngine.SegmentGlob)) { try { File.Delete(f); } catch { } }

        var exe = FfmpegLocator.Resolve() ?? throw new InvalidOperationException("ffmpeg not found.");

        // Capture first so we know the source size, then size the scaler + ffmpeg.
        _capture = new WgcCapture();
        _capture.Initialize();
        var (dw, dh) = TargetDims(_capture.Width, _capture.Height);
        _scaler = new GpuScaler(_capture.Device, _capture.Context, _capture.Width, _capture.Height, dw, dh);

        int fps = Math.Clamp(s.Fps, 24, 240);

        // Audio: desktop+mic mix over a named pipe (video takes ffmpeg's stdin).
        _mixer = new AudioMixer(s.MicDeviceId, s.DesktopGain, s.MicGain);
        bool audioOk = _mixer.Initialize();
        if (audioOk)
            _audioPipe = new NamedPipeServerStream(AudioPipeName, PipeDirection.Out, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        else { _mixer.Dispose(); _mixer = null; }

        var psi = FfmpegLocator.StartInfo(exe, BuildArgs(s, bufferDir, dw, dh, fps, audioOk), redirectStdin: true);
        _proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _proc.Start();
        try { _job.Assign(_proc.Handle); } catch { }
        try { _proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
        _ = Task.Run(() => { try { while (_proc.StandardError.ReadLine() is { } l) Debug.WriteLine("[nffmpeg] " + l); } catch { } });

        if (audioOk)
            _ = Task.Run(() => { try { _audioPipe!.WaitForConnection(); _mixer!.Start(_audioPipe); } catch { } });

        _loop = new Thread(() => CaptureLoop(_proc.StandardInput.BaseStream, dw, dh, fps))
        { IsBackground = true, Name = "replayd-wgc", Priority = ThreadPriority.AboveNormal };
        _loop.Start();
    }

    private void CaptureLoop(Stream ffmpegIn, int w, int h, int fps)
    {
        // NV12 is w*h (Y) + w*h/2 (interleaved UV).
        var nv12 = new byte[w * h + w * (h / 2)];
        bool haveFrame = false;
        var clock = Stopwatch.StartNew();
        long frames = 0;
        double frameMs = 1000.0 / fps;

        while (_wantRunning)
        {
            // Pace to the target fps.
            double due = frames * frameMs;
            double now = clock.Elapsed.TotalMilliseconds;
            if (now < due) { Thread.Sleep(Math.Max(1, (int)(due - now))); continue; }

            try
            {
                bool got = _capture!.TryProcessLatest(tex => _scaler!.Process(tex));
                if (got) { DownloadInto(_scaler!.Output, w, h, nv12); haveFrame = true; }
                if (haveFrame) ffmpegIn.Write(nv12, 0, nv12.Length);   // CFR: repeat last frame if nothing new
            }
            catch { break; } // pipe closed / device lost → stop the loop
            frames++;
        }
        try { ffmpegIn.Flush(); } catch { }
    }

    private void DownloadInto(ID3D11Texture2D nv12Tex, int w, int h, byte[] dst)
    {
        using var staging = _capture!.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = Vortice.DXGI.Format.NV12,
            SampleDescription = new Vortice.DXGI.SampleDescription(1, 0), Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None, CPUAccessFlags = CpuAccessFlags.Read, MiscFlags = ResourceOptionFlags.None,
        });
        var ctx = _capture.Context;
        ctx.CopyResource(staging, nv12Tex);
        var map = ctx.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        int pitch = (int)map.RowPitch;
        unsafe
        {
            byte* p = (byte*)map.DataPointer;
            int o = 0;
            for (int y = 0; y < h; y++) { for (int x = 0; x < w; x++) dst[o++] = p[(long)y * pitch + x]; }
            byte* uv = p + (long)h * pitch;
            for (int y = 0; y < h / 2; y++) { for (int x = 0; x < w; x++) dst[o++] = uv[(long)y * pitch + x]; }
        }
        ctx.Unmap(staging, 0);
    }

    private static IEnumerable<string> BuildArgs(AppSettings s, string bufferDir, int w, int h, int fps, bool audioOk)
    {
        int seg = Math.Clamp(s.SegmentSeconds, 1, 10);
        int wrap = (int)Math.Ceiling((double)Math.Max(s.BufferSeconds, seg) / seg) + 3;
        var profile = EncoderProfile.For(s);

        yield return "-hide_banner"; yield return "-loglevel"; yield return "error";
        // Video (input 0): raw NV12 (already limited-range BT.709 from the Video Processor) on stdin.
        yield return "-f"; yield return "rawvideo";
        yield return "-pix_fmt"; yield return "nv12";
        yield return "-s"; yield return $"{w}x{h}";
        yield return "-r"; yield return fps.ToString();
        yield return "-i"; yield return "pipe:0";
        // Audio (input 1): mixed desktop+mic over a named pipe.
        if (audioOk)
        {
            yield return "-f"; yield return "s16le";
            yield return "-ar"; yield return "48000";
            yield return "-ac"; yield return "2";
            yield return "-i"; yield return $@"\\.\pipe\{AudioPipeName}";
        }

        yield return "-map"; yield return "0:v";
        foreach (var a in profile.VideoCodecArgs(s)) yield return a;
        if (audioOk)
        {
            yield return "-map"; yield return "1:a";
            yield return "-c:a"; yield return "aac";
            yield return "-b:a"; yield return "160k";
        }

        yield return "-f"; yield return "segment";
        yield return "-segment_time"; yield return seg.ToString();
        yield return "-segment_wrap"; yield return wrap.ToString();
        yield return "-reset_timestamps"; yield return "1";
        yield return "-segment_format"; yield return "mp4";
        yield return "-y";
        yield return Path.Combine(bufferDir, BufferEngine.SegmentPattern);
    }

    private void TeardownLocked()
    {
        var loop = _loop; _loop = null;
        try { loop?.Join(500); } catch { }

        try { _mixer?.Stop(); } catch { }
        _mixer?.Dispose(); _mixer = null;
        try { _audioPipe?.Dispose(); } catch { }
        _audioPipe = null;

        var p = _proc; _proc = null;
        if (p is not null)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            try { p.Dispose(); } catch { }
        }
        try { _scaler?.Dispose(); } catch { }
        _scaler = null;
        try { _capture?.Dispose(); } catch { }
        _capture = null;
    }

    public void Dispose()
    {
        lock (_gate) { _wantRunning = false; TeardownLocked(); }
        _job.Dispose();
    }
}
