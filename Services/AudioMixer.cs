using System.Diagnostics;
using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Replayd.Services;

/// <summary>
/// Captures desktop (WASAPI loopback) and microphone audio, resamples both to 48 kHz stereo,
/// mixes them into one track with per-source gain, and streams it as interleaved s16le on an
/// independent real-time clock (so silence still produces samples) into ffmpeg's stdin.
/// </summary>
public sealed class AudioMixer : IDisposable
{
    private const int Rate = 48000;
    private const int Channels = 2;
    private const int ChunkFrames = 960;           // 20 ms
    private const int ChunkSamples = ChunkFrames * Channels;

    private readonly string? _micDeviceId;
    private readonly double _desktopGain;
    private readonly double _micGain;

    private WasapiLoopbackCapture? _loopback;
    private WasapiCapture? _mic;
    private MixingSampleProvider? _mixer;
    private Thread? _pump;
    private volatile bool _running;
    private Stream? _out;

    public AudioMixer(string? micDeviceId, double desktopGain, double micGain)
    {
        _micDeviceId = micDeviceId;
        _desktopGain = desktopGain;
        _micGain = micGain;
    }

    /// <summary>Opens capture devices and starts them filling. Returns false if no source came up.</summary>
    public bool Initialize()
    {
        var sources = new List<ISampleProvider>();

        // Desktop loopback (default render endpoint).
        try
        {
            _loopback = new WasapiLoopbackCapture();
            var buf = new BufferedWaveProvider(_loopback.WaveFormat)
            {
                BufferDuration = TimeSpan.FromSeconds(2),
                DiscardOnBufferOverflow = true,
                ReadFully = true,
            };
            _loopback.DataAvailable += (_, e) => buf.AddSamples(e.Buffer, 0, e.BytesRecorded);
            sources.Add(ToMix(buf, _desktopGain));
            _loopback.StartRecording();
        }
        catch { SafeDispose(ref _loopback); }

        // Microphone (optional). "" disables it; null = system default.
        if (_micDeviceId != "")
        {
            try
            {
                var device = ResolveMic(_micDeviceId);
                if (device is not null)
                {
                    _mic = new WasapiCapture(device);
                    var buf = new BufferedWaveProvider(_mic.WaveFormat)
                    {
                        BufferDuration = TimeSpan.FromSeconds(2),
                        DiscardOnBufferOverflow = true,
                        ReadFully = true,
                    };
                    _mic.DataAvailable += (_, e) => buf.AddSamples(e.Buffer, 0, e.BytesRecorded);
                    sources.Add(ToMix(buf, _micGain));
                    _mic.StartRecording();
                }
            }
            catch { SafeDispose(ref _mic); }
        }

        if (sources.Count == 0) return false;

        _mixer = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(Rate, Channels))
        {
            ReadFully = true,
        };
        foreach (var s in sources) _mixer.AddMixerInput(s);
        return true;
    }

    /// <summary>Begins the pump that writes mixed s16le to <paramref name="output"/> (ffmpeg stdin).</summary>
    public void Start(Stream output)
    {
        if (_mixer is null) return;
        _out = output;
        _running = true;
        _pump = new Thread(Pump) { IsBackground = true, Name = "replayd-audio", Priority = ThreadPriority.AboveNormal };
        _pump.Start();
    }

    private void Pump()
    {
        var mixer = _mixer!;
        var floats = new float[ChunkSamples];
        var bytes = new byte[ChunkSamples * 2];
        long framesWritten = 0;
        var clock = Stopwatch.StartNew();

        while (_running)
        {
            // Pace to real time: never run more than ~2 chunks ahead of the wall clock.
            double targetFrames = clock.Elapsed.TotalSeconds * Rate;
            if (framesWritten > targetFrames + ChunkFrames * 2)
            {
                Thread.Sleep(3);
                continue;
            }

            int n = mixer.Read(floats, 0, ChunkSamples); // ReadFully => n == ChunkSamples
            int b = 0;
            for (int i = 0; i < n; i++)
            {
                int v = (int)(floats[i] * 32767f);
                if (v > 32767) v = 32767; else if (v < -32768) v = -32768;
                bytes[b++] = (byte)(v & 0xFF);
                bytes[b++] = (byte)((v >> 8) & 0xFF);
            }

            try
            {
                _out!.Write(bytes, 0, b);
            }
            catch
            {
                break; // pipe closed (ffmpeg stopping) — end the pump
            }

            framesWritten += n / Channels;
        }
    }

    public void Stop()
    {
        _running = false;
        try { _pump?.Join(500); } catch { }
        try { _loopback?.StopRecording(); } catch { }
        try { _mic?.StopRecording(); } catch { }
        try { _out?.Flush(); } catch { }
    }

    private ISampleProvider ToMix(BufferedWaveProvider buffer, double gain)
    {
        ISampleProvider sp = buffer.ToSampleProvider();
        if (sp.WaveFormat.Channels == 1)
            sp = new MonoToStereoSampleProvider(sp);
        else if (sp.WaveFormat.Channels > 2)
            sp = new MultiplexingSampleProvider(new[] { sp }, 2); // take first two channels
        if (sp.WaveFormat.SampleRate != Rate)
            sp = new WdlResamplingSampleProvider(sp, Rate);
        return new VolumeSampleProvider(sp) { Volume = (float)Math.Clamp(gain, 0, 4) };
    }

    private static MMDevice? ResolveMic(string? id)
    {
        using var en = new MMDeviceEnumerator();
        if (id is null)
        {
            return en.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia)
                ? en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia)
                : null;
        }
        foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            if (d.ID == id) return d;
        }
        return null;
    }

    private static void SafeDispose<T>(ref T? d) where T : class, IDisposable
    {
        try { d?.Dispose(); } catch { }
        d = null;
    }

    public void Dispose()
    {
        Stop();
        SafeDispose(ref _loopback);
        SafeDispose(ref _mic);
    }
}

/// <summary>Enumerates capture devices for the settings UI.</summary>
public static class AudioDevices
{
    public readonly record struct Mic(string Id, string Name);

    public static List<Mic> Microphones()
    {
        var list = new List<Mic>();
        try
        {
            using var en = new MMDeviceEnumerator();
            foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
                list.Add(new Mic(d.ID, d.FriendlyName));
        }
        catch { }
        return list;
    }
}
