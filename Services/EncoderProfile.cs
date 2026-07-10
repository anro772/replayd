using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Replayd.Services;

public enum GpuVendor { Amd, Nvidia, Other }

/// <summary>
/// Picks the capture/encode pipeline for the machine's GPU and builds the ffmpeg video args.
///
/// Color: the desktop is full-range RGB. AMD's av1_amf converts BGRA→YUV correctly on its own, so
/// on AMD at native resolution we stay fully on the GPU (ddagrab→av1_amf). Every other path
/// (any scaling, or NVIDIA/CPU encoders that can't take D3D11 frames) does an explicit, color-correct
/// full→limited conversion on the CPU (scale ... in_range=full:out_range=limited). We never use
/// scale_d3d11 — it does a wrong range conversion that crushes the blacks.
/// </summary>
public sealed class EncoderProfile
{
    public GpuVendor Vendor { get; }
    public string VideoCodec { get; }         // e.g. av1_amf, av1_nvenc, hevc_nvenc, libx264
    public string Description { get; }         // e.g. "AMD · AV1 (AMF)"
    private enum Family { Amf, Nvenc, Software }
    private readonly Family _family;

    private EncoderProfile(GpuVendor vendor, string codec, Family family, string desc)
    {
        Vendor = vendor; VideoCodec = codec; _family = family; Description = desc;
    }

    // Hardware detection is cached (GPU + available encoders don't change at runtime); the codec
    // is then chosen per-call from the user's Encoder setting.
    private static GpuVendor? _vendorCache;
    private static HashSet<string>? _haveCache;
    private static GpuVendor DetectedVendor => _vendorCache ??= DetectVendor();
    private static HashSet<string> Available => _haveCache ??= ProbeEncoders();

    /// <summary>Auto-picked profile (used for the badge default / callers that don't have settings).</summary>
    public static EncoderProfile Current => For("auto");

    public static EncoderProfile For(AppSettings s) => For(s.Encoder);

    /// <summary>Resolves a profile for the given encoder preference ("auto" | "av1" | "hevc" | "h264").</summary>
    public static EncoderProfile For(string? encoderPref)
    {
        var vendor = DetectedVendor;
        string codec = ResolveCodec(vendor, Available, encoderPref);

        var family = codec.EndsWith("_amf") ? Family.Amf
                   : codec.EndsWith("_nvenc") ? Family.Nvenc
                   : Family.Software;

        string codecShort = codec.Split('_')[0].ToUpperInvariant(); // AV1 / HEVC / H264 / LIBX264
        if (codecShort == "LIBX264") codecShort = "H.264";
        string vendorName = vendor switch { GpuVendor.Nvidia => "NVIDIA", GpuVendor.Amd => "AMD", _ => "Software" };
        string api = family switch { Family.Amf => "AMF", Family.Nvenc => "NVENC", _ => "x264" };
        return new EncoderProfile(vendor, codec, family, $"{vendorName} · {codecShort} ({api})");
    }

    private static string ResolveCodec(GpuVendor vendor, HashSet<string> have, string? pref)
    {
        string suffix = vendor switch { GpuVendor.Amd => "_amf", GpuVendor.Nvidia => "_nvenc", _ => "" };
        // h264_amf can't take the GPU-direct BGRA path and deadlocks the live segment muxer with the
        // audio pipe — not offered on AMD (AV1/HEVC cover it and stay fully on the GPU).
        if (vendor == GpuVendor.Amd && pref == "h264") pref = "auto";
        if (suffix.Length > 0 && pref is "av1" or "hevc" or "h264")
        {
            string want = pref + suffix;
            if (have.Contains(want)) return want;   // explicit, available
        }
        // auto (or requested codec unavailable) → best available in preference order
        string[] order = vendor switch
        {
            GpuVendor.Nvidia => new[] { "av1_nvenc", "hevc_nvenc", "h264_nvenc", "libx264" },
            GpuVendor.Amd    => new[] { "av1_amf", "hevc_amf", "h264_amf", "libx264" },
            _                => new[] { "libx264" },
        };
        return order.FirstOrDefault(have.Contains) ?? "libx264";
    }

    public readonly record struct EncoderOption(string Value, string Label);

    /// <summary>Encoder choices to show in the UI for this machine's GPU (Auto + available hardware codecs).</summary>
    public static List<EncoderOption> AvailableEncoders()
    {
        var list = new List<EncoderOption> { new("auto", "Auto (best)") };
        string suffix = DetectedVendor switch { GpuVendor.Amd => "_amf", GpuVendor.Nvidia => "_nvenc", _ => "" };
        if (suffix.Length > 0)
        {
            if (Available.Contains("av1" + suffix)) list.Add(new("av1", "AV1"));
            if (Available.Contains("hevc" + suffix)) list.Add(new("hevc", "HEVC"));
            // h264_amf is excluded on AMD (can't take the GPU-direct path; stalls the live muxer).
            if (DetectedVendor != GpuVendor.Amd && Available.Contains("h264" + suffix)) list.Add(new("h264", "H.264"));
        }
        return list;
    }

    // ---- video args ----

    private static (int w, int h)? TargetDims(string resolution) => resolution switch
    {
        "1080p" => (1920, 1080),
        "720p"  => (1280, 720),
        _       => null, // native
    };

    /// <summary>The -filter_complex graph that produces the [v] pad.</summary>
    public string VideoFilter(AppSettings s)
    {
        int mon = Math.Max(0, s.MonitorIndex);
        int fps = Math.Clamp(s.Fps, 24, 240);
        var dims = TargetDims(s.Resolution);
        string src = $"ddagrab=output_idx={mon}:framerate={fps}";

        // AMD, native res: keep D3D11 BGRA on the GPU straight into the encoder (color-correct).
        // Only av1_amf/hevc_amf accept BGRA surfaces; h264_amf rejects them (SubmitInput error 18),
        // so it must go through the NV12 convert path below.
        bool bgraDirect = _family == Family.Amf && dims is null && VideoCodec is "av1_amf" or "hevc_amf";
        if (bgraDirect)
            return $"{src}[v]";

        // Everything else: download, convert full→limited (color-correct), optionally resize.
        string conv = dims is { } d
            ? $"scale={d.w}:{d.h}:in_range=full:out_range=limited:flags=bilinear"
            : "scale=iw:ih:in_range=full:out_range=limited";
        return $"{src},hwdownload,format=bgra,{conv},format=nv12[v]";
    }

    /// <summary>The -c:v ... rate-control, GOP and color-tag args (video only).</summary>
    public IEnumerable<string> VideoCodecArgs(AppSettings s)
    {
        int fps = Math.Clamp(s.Fps, 24, 240);
        int seg = Math.Clamp(s.SegmentSeconds, 1, 10);
        int gop = fps * seg;
        long bitrate = (long)Math.Clamp(s.BitrateMbps, 2, 200) * 1_000_000;
        long maxrate = (long)(bitrate * 1.5);

        yield return "-c:v"; yield return VideoCodec;
        switch (_family)
        {
            case Family.Amf:
                yield return "-usage"; yield return "lowlatency";
                yield return "-rc"; yield return "vbr_latency";
                // A replay buffer doesn't need max compression — the fast preset with no
                // pre-analysis keeps the media engine (and power draw) light.
                yield return "-quality"; yield return "speed";
                yield return "-preanalysis"; yield return "false";
                yield return "-b:v"; yield return bitrate.ToString();
                yield return "-maxrate"; yield return maxrate.ToString();
                break;
            case Family.Nvenc:
                yield return "-preset"; yield return "p4";       // fast; replay buffer, not archival
                yield return "-tune"; yield return "ll";         // low-latency
                yield return "-rc"; yield return "vbr";
                yield return "-b:v"; yield return bitrate.ToString();
                yield return "-maxrate"; yield return maxrate.ToString();
                break;
            default: // libx264
                yield return "-preset"; yield return "veryfast";
                yield return "-b:v"; yield return bitrate.ToString();
                yield return "-maxrate"; yield return maxrate.ToString();
                yield return "-bufsize"; yield return (maxrate * 2).ToString();
                yield return "-pix_fmt"; yield return "yuv420p";
                break;
        }
        yield return "-g"; yield return gop.ToString();
        // Tag the stream so players interpret the limited-range BT.709 output correctly.
        yield return "-color_range"; yield return "tv";
        yield return "-colorspace"; yield return "bt709";
        yield return "-color_primaries"; yield return "bt709";
        yield return "-color_trc"; yield return "bt709";
    }

    // ---- detection ----

    private static HashSet<string> ProbeEncoders()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var exe = FfmpegLocator.Resolve();
            if (exe is null) return set;
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-encoders");
            using var p = Process.Start(psi);
            if (p is null) return set;
            string outp = p.StandardOutput.ReadToEnd();
            p.WaitForExit(4000);
            foreach (var name in new[] { "av1_amf", "hevc_amf", "h264_amf", "av1_nvenc", "hevc_nvenc", "h264_nvenc", "libx264" })
                if (outp.Contains(" " + name + " ")) set.Add(name);
        }
        catch { }
        return set;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

    private const int DISPLAY_DEVICE_ATTACHED_TO_DESKTOP = 0x1;

    private static GpuVendor DetectVendor()
    {
        try
        {
            for (uint i = 0; ; i++)
            {
                var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
                if (!EnumDisplayDevices(null, i, ref dd, 0)) break;
                if ((dd.StateFlags & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) == 0) continue;
                var name = dd.DeviceString?.ToUpperInvariant() ?? "";
                if (name.Contains("NVIDIA") || name.Contains("GEFORCE") || name.Contains("RTX") || name.Contains("GTX"))
                    return GpuVendor.Nvidia;
                if (name.Contains("AMD") || name.Contains("RADEON"))
                    return GpuVendor.Amd;
            }
        }
        catch { }
        // If the display adapter didn't identify, fall back to whichever hardware encoder exists.
        var have = ProbeEncoders();
        if (have.Contains("av1_amf") || have.Contains("hevc_amf")) return GpuVendor.Amd;
        if (have.Contains("av1_nvenc") || have.Contains("hevc_nvenc")) return GpuVendor.Nvidia;
        return GpuVendor.Other;
    }
}
