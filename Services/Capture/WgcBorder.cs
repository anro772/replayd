using System.Runtime.InteropServices;
using Windows.Graphics.Capture;
using WinRT;

namespace Replayd.Services.Capture;

/// <summary>
/// Turns off the yellow "this is being captured" outline Windows draws around a WGC capture target.
///
/// The knob is <c>GraphicsCaptureSession.IsBorderRequired</c>, which lives on IGraphicsCaptureSession3
/// (Windows 11 / build 22000+). The project targets the 10.0.19041 projections, which don't surface
/// it, so — as with IGraphicsCaptureItemInterop in <see cref="WgcCapture"/> — we go at the COM
/// interface directly instead of raising the TFM.
/// </summary>
internal static class WgcBorder
{
    // IGraphicsCaptureSession3. Derives from IInspectable, so the three IInspectable slots have to be
    // declared before the real methods for the vtable to line up under InterfaceIsIUnknown.
    [ComImport, Guid("f2cdd966-22ae-5ea1-9596-3a289344c3be"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureSession3
    {
        [PreserveSig] int GetIids(out int count, out IntPtr iids);
        [PreserveSig] int GetRuntimeClassName(out IntPtr name);
        [PreserveSig] int GetTrustLevel(out int level);
        [PreserveSig] int get_IsBorderRequired(out byte value);
        [PreserveSig] int put_IsBorderRequired(byte value);
    }

    /// <summary>
    /// Best-effort: hides the capture border. Returns the HRESULT (0 = hidden), or a negative
    /// sentinel if the interface isn't there at all — i.e. Windows 10, where the border is unavoidable.
    /// </summary>
    public static int TryHide(GraphicsCaptureSession session)
    {
        try
        {
            var s3 = session.As<IGraphicsCaptureSession3>();
            return s3.put_IsBorderRequired(0);
        }
        catch (Exception ex)
        {
            return ex.HResult != 0 ? ex.HResult : -1;
        }
    }
}
