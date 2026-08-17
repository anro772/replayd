using System.Runtime.InteropServices;
using System.Threading;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;

namespace Replayd.Services.Capture;

/// <summary>
/// Windows.Graphics.Capture (WGC) desktop capture into D3D11 BGRA textures (Stage-2 native engine).
/// Exposes the D3D11 device so downstream stages (GpuScaler, encoder) share it for zero-copy work.
/// </summary>
public sealed class WgcCapture : IDisposable
{
    // ---- interop ----
    [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess { IntPtr GetInterface([In] ref Guid iid); }

    [DllImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice", SetLastError = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    private const uint MONITOR_DEFAULTTOPRIMARY = 1;

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string src, int length, out IntPtr hstring);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(IntPtr hstring);
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(IntPtr classId, [In] ref Guid iid, out IntPtr factory);

    private static readonly Guid IID_IGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid IID_IGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid ID3D11Texture2D_Guid = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    // ---- state ----
    public ID3D11Device Device { get; private set; } = null!;
    public ID3D11DeviceContext Context { get; private set; } = null!;
    private IDirect3DDevice _rtDevice = null!;
    private GraphicsCaptureItem _item = null!;
    private Direct3D11CaptureFramePool _pool = null!;
    private GraphicsCaptureSession _session = null!;
    public int Width { get; private set; }
    public int Height { get; private set; }

    /// <summary>Create the D3D11 device and start capturing the primary monitor.</summary>
    public void Initialize()
    {
        D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, null,
            out ID3D11Device device, out ID3D11DeviceContext context).CheckError();
        Device = device; Context = context;
        using (var dxgi = Device.QueryInterface<IDXGIDevice>())
        {
            CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out IntPtr inspectable);
            _rtDevice = MarshalInspectable<IDirect3DDevice>.FromAbi(inspectable);
            Marshal.Release(inspectable);
        }

        _item = CreateItemForPrimaryMonitor();
        Width = _item.Size.Width; Height = _item.Size.Height;
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            _rtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _item.Size);
        _session = _pool.CreateCaptureSession(_item);
        try { _session.IsCursorCaptureEnabled = true; } catch { }
        // Suppress the yellow capture outline — otherwise it frames the screen the whole time the
        // buffer is armed, and gets recorded into every saved clip.
        WgcBorder.TryHide(_session);
        _session.StartCapture();
    }

    /// <summary>
    /// If a new frame is available, drain to the newest, invoke <paramref name="use"/> with its BGRA
    /// texture (valid only during the callback), and return true. Non-blocking; returns false if no new frame.
    /// </summary>
    public bool TryProcessLatest(Action<ID3D11Texture2D> use)
    {
        Direct3D11CaptureFrame? latest = null;
        while (_pool.TryGetNextFrame() is { } f) { latest?.Dispose(); latest = f; }
        if (latest is null) return false;
        try
        {
            var access = latest.Surface.As<IDirect3DDxgiInterfaceAccess>();
            var iid = ID3D11Texture2D_Guid;
            IntPtr p = access.GetInterface(ref iid);
            using var tex = new ID3D11Texture2D(p);
            use(tex);
            return true;
        }
        finally { latest.Dispose(); }
    }

    /// <summary>Polls up to <paramref name="timeoutMs"/> for a frame and processes it. Returns false on timeout.</summary>
    public bool WaitAndProcess(int timeoutMs, Action<ID3D11Texture2D> use)
    {
        var end = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < end)
        {
            if (TryProcessLatest(use)) return true;
            Thread.Sleep(4);
        }
        return false;
    }

    private static unsafe GraphicsCaptureItem CreateItemForPrimaryMonitor()
    {
        IntPtr hmon = MonitorFromPoint(new POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTOPRIMARY);
        const string cls = "Windows.Graphics.Capture.GraphicsCaptureItem";
        WindowsCreateString(cls, cls.Length, out IntPtr hcls);
        var interopIid = IID_IGraphicsCaptureItemInterop;
        int hr = RoGetActivationFactory(hcls, ref interopIid, out IntPtr factory);
        WindowsDeleteString(hcls);
        if (hr != 0 || factory == IntPtr.Zero)
            throw Marshal.GetExceptionForHR(hr) ?? new InvalidOperationException($"RoGetActivationFactory 0x{hr:X}");
        try
        {
            // vtable: 0-2 IUnknown, 3 CreateForWindow, 4 CreateForMonitor(this, HMONITOR, REFIID, void** out)
            IntPtr vtbl = *(IntPtr*)factory;
            var createForMonitor = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)
                *(IntPtr*)(vtbl + 4 * IntPtr.Size);
            Guid itemIid = IID_IGraphicsCaptureItem;
            IntPtr itemPtr;
            int hr2 = createForMonitor(factory, hmon, &itemIid, &itemPtr);
            if (hr2 != 0) throw Marshal.GetExceptionForHR(hr2) ?? new InvalidOperationException($"CreateForMonitor 0x{hr2:X}");
            var item = GraphicsCaptureItem.FromAbi(itemPtr);
            Marshal.Release(itemPtr);
            return item;
        }
        finally { Marshal.Release(factory); }
    }

    public void Dispose()
    {
        try { _session?.Dispose(); } catch { }
        try { _pool?.Dispose(); } catch { }
        Context?.Dispose();
        Device?.Dispose();
    }
}
