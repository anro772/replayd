using System.IO;
using Vortice.Direct3D11;
using Vortice.DXGI;
using SD = System.Drawing;
using SDI = System.Drawing.Imaging;

namespace Replayd.Services.Capture;

/// <summary>Dev-only correctness gates for the native capture engine, driven by CLI flags.</summary>
public static class CaptureTests
{
    /// <summary>Gate 1: capture one WGC frame of the primary monitor → PNG.</summary>
    public static string GrabFrame(string outPng)
    {
        try
        {
            using var cap = new WgcCapture();
            cap.Initialize();
            bool ok = cap.WaitAndProcess(4000, tex => SaveBgraTexturePng(cap.Device, cap.Context, tex, outPng));
            return ok ? "OK" : "no frame within 4s";
        }
        catch (Exception ex) { return ex.ToString(); }
    }

    /// <summary>Gate 2: capture → GPU scale to NV12 (dstW×dstH) → raw .nv12 file (view via ffmpeg).</summary>
    public static string ScaleToNv12(string outRaw, int dstW, int dstH)
    {
        try
        {
            using var cap = new WgcCapture();
            cap.Initialize();
            using var scaler = new GpuScaler(cap.Device, cap.Context, cap.Width, cap.Height, dstW, dstH);
            if (!cap.WaitAndProcess(4000, tex => scaler.Process(tex))) return "no frame within 4s";
            DownloadNv12(cap.Device, cap.Context, scaler.Output, dstW, dstH, outRaw);
            return $"OK {dstW}x{dstH}";
        }
        catch (Exception ex) { return ex.ToString(); }
    }

    /// <summary>Gate 3: run the native engine (WGC→VP→ffmpeg) for N seconds → report segments written.</summary>
    public static string NativeRun(int seconds)
    {
        try
        {
            var settings = new SettingsService();
            settings.Load();
            using var eng = new NativeBufferEngine(settings);
            eng.Start();
            System.Threading.Thread.Sleep(seconds * 1000);
            eng.Stop();
            var dir = settings.ResolvedBufferDir;
            var segs = System.IO.Directory.GetFiles(dir, BufferEngine.SegmentGlob)
                .Where(f => new System.IO.FileInfo(f).Length > 0).ToList();
            return $"OK segments={segs.Count} newest={(segs.Count > 0 ? System.IO.Path.GetFileName(segs[^1]) : "none")}";
        }
        catch (Exception ex) { return ex.ToString(); }
    }

    private static void SaveBgraTexturePng(ID3D11Device device, ID3D11DeviceContext ctx, ID3D11Texture2D tex, string outPng)
    {
        var d = tex.Description;
        int w = (int)d.Width, h = (int)d.Height;
        using var staging = device.CreateTexture2D(new Texture2DDescription
        {
            Width = d.Width, Height = d.Height, MipLevels = 1, ArraySize = 1, Format = d.Format,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None, CPUAccessFlags = CpuAccessFlags.Read, MiscFlags = ResourceOptionFlags.None,
        });
        ctx.CopyResource(staging, tex);
        var map = ctx.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        int pitch = (int)map.RowPitch;
        using var bmp = new SD.Bitmap(w, h, SDI.PixelFormat.Format32bppArgb);
        var bd = bmp.LockBits(new SD.Rectangle(0, 0, w, h), SDI.ImageLockMode.WriteOnly, SDI.PixelFormat.Format32bppArgb);
        unsafe
        {
            byte* src = (byte*)map.DataPointer, dst = (byte*)bd.Scan0;
            int rb = w * 4;
            for (int y = 0; y < h; y++) Buffer.MemoryCopy(src + (long)y * pitch, dst + (long)y * bd.Stride, rb, rb);
        }
        bmp.UnlockBits(bd);
        ctx.Unmap(staging, 0);
        bmp.Save(outPng, SDI.ImageFormat.Png);
    }

    private static void DownloadNv12(ID3D11Device device, ID3D11DeviceContext ctx, ID3D11Texture2D nv12, int w, int h, string outRaw)
    {
        using var staging = device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1, Format = Format.NV12,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None, CPUAccessFlags = CpuAccessFlags.Read, MiscFlags = ResourceOptionFlags.None,
        });
        ctx.CopyResource(staging, nv12);
        var map = ctx.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        int pitch = (int)map.RowPitch;
        var outBytes = new byte[w * h + w * (h / 2)];
        unsafe
        {
            byte* p = (byte*)map.DataPointer;
            int o = 0;
            for (int y = 0; y < h; y++) { for (int x = 0; x < w; x++) outBytes[o++] = p[(long)y * pitch + x]; }       // Y
            byte* uv = p + (long)h * pitch;
            for (int y = 0; y < h / 2; y++) { for (int x = 0; x < w; x++) outBytes[o++] = uv[(long)y * pitch + x]; }   // interleaved UV
        }
        ctx.Unmap(staging, 0);
        File.WriteAllBytes(outRaw, outBytes);
    }
}
