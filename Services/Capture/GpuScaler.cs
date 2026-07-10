using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Replayd.Services.Capture;

/// <summary>
/// D3D11 Video Processor: fixed-function GPU scale of a full-range BGRA texture to a limited-range
/// BT.709 NV12 texture. This is the color-correct GPU downscale that ffmpeg's filters couldn't do
/// on AMD (vpp_amf/scale_d3d11/libplacebo all failed/distorted).
/// </summary>
public sealed class GpuScaler : IDisposable
{
    private readonly ID3D11DeviceContext _context;
    private readonly ID3D11VideoDevice _vdevice;
    private readonly ID3D11VideoContext _vcontext;
    private readonly ID3D11VideoProcessorEnumerator _enum;
    private readonly ID3D11VideoProcessor _proc;
    private readonly ID3D11VideoProcessorOutputView _outView;

    public ID3D11Texture2D Output { get; }   // NV12, dst size
    public int DstWidth { get; }
    public int DstHeight { get; }

    public GpuScaler(ID3D11Device device, ID3D11DeviceContext context, int srcW, int srcH, int dstW, int dstH)
    {
        _context = context;
        DstWidth = dstW; DstHeight = dstH;
        _vdevice = device.QueryInterface<ID3D11VideoDevice>();
        _vcontext = context.QueryInterface<ID3D11VideoContext>();

        var content = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputFrameRate = new Rational(60, 1),
            InputWidth = (uint)srcW, InputHeight = (uint)srcH,
            OutputFrameRate = new Rational(60, 1),
            OutputWidth = (uint)dstW, OutputHeight = (uint)dstH,
            Usage = VideoUsage.PlaybackNormal,
        };
        _enum = _vdevice.CreateVideoProcessorEnumerator(content);
        _proc = _vdevice.CreateVideoProcessor(_enum, 0);

        // Input = full-range RGB (BT.709); output = studio(limited)-range YCbCr BT.709.
        using (var vc1 = _vcontext.QueryInterface<ID3D11VideoContext1>())
        {
            vc1.VideoProcessorSetStreamColorSpace1(_proc, 0, ColorSpaceType.RgbFullG22NoneP709); // DXGI 0: full RGB BT.709
            vc1.VideoProcessorSetOutputColorSpace1(_proc, (ColorSpaceType)8);                    // DXGI 8: YCbCr studio G22 left P709
        }

        Output = device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)dstW, Height = (uint)dstH, MipLevels = 1, ArraySize = 1, Format = Format.NV12,
            SampleDescription = new SampleDescription(1, 0), Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget, CPUAccessFlags = CpuAccessFlags.None, MiscFlags = ResourceOptionFlags.None,
        });
        _outView = _vdevice.CreateVideoProcessorOutputView(Output, _enum,
            new VideoProcessorOutputViewDescription { ViewDimension = VideoProcessorOutputViewDimension.Texture2D });
    }

    /// <summary>Scale+convert the source BGRA texture into <see cref="Output"/> (reused each call).</summary>
    public void Process(ID3D11Texture2D src)
    {
        using var inView = _vdevice.CreateVideoProcessorInputView(src, _enum,
            new VideoProcessorInputViewDescription
            {
                ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = 0 },
            });

        var stream = new VideoProcessorStream
        {
            Enable = true,
            InputSurface = inView,
        };
        _vcontext.VideoProcessorBlt(_proc, _outView, 0, 1, new[] { stream });
    }

    public void Dispose()
    {
        _outView?.Dispose();
        Output?.Dispose();
        _proc?.Dispose();
        _enum?.Dispose();
        _vcontext?.Dispose();
        _vdevice?.Dispose();
    }
}
