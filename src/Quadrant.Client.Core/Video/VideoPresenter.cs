using DirectN;
using DirectN.Extensions.Com;
using Quadrant.Codec.Av1;
using Quadrant.Gpu;
using Quadrant.Interop;

namespace Quadrant.Client.Video;

/// <summary>Draws over the video in the same back buffer, so the window keeps a single swap chain.</summary>
public interface IFrameOverlay
{
    bool IsVisible { get; }

    /// <summary>Called between BeginDraw and EndDraw, in back-buffer pixels.</summary>
    void Draw(ID2D1DeviceContext context, float width, float height);
}

/// <summary>
/// Shows decoded NV12 pictures in a window: the D3D11 video processor converts BT.709 limited-range YCbCr to RGB
/// and scales the picture into the back buffer of a flip-model swap chain, letterboxed. An overlay is drawn on top
/// with Direct2D. Presents without waiting for vertical blank, tearing where the system allows it, so a full-screen
/// window keeps its independent flip even with the overlay showing. Owns its D3D11 device; single-threaded.
/// </summary>
public sealed unsafe class VideoPresenter : IDisposable
{
    private const uint BufferCount = 2;

    private readonly IComObject<ID3D11Device> _device;
    private readonly IComObject<ID3D11DeviceContext> _context;
    private readonly ID3D11VideoDevice _videoDevice;
    private readonly ID3D11VideoContext _videoContext;
    private readonly IComObject<IDXGISwapChain1> _swapChain;
    private IComObject<ID3D11VideoProcessorEnumerator>? _enumerator;
    private IComObject<ID3D11VideoProcessor>? _processor;
    private readonly Dictionary<(nint Texture, uint Subresource), (IComObject<ID3D11VideoProcessorInputView> View, nint Pointer)> _inputViews = [];
    private readonly D3D11_VIDEO_PROCESSOR_STREAM[] _streams = new D3D11_VIDEO_PROCESSOR_STREAM[1];
    private readonly uint _swapChainFlags;
    private readonly DXGI_PRESENT _presentFlags;
    private uint _videoWidth;
    private uint _videoHeight;
    private IComObject<ID3D11VideoProcessorOutputView>? _outputView;
    private IComObject<ID2D1DeviceContext>? _d2dContext;
    private IComObject<ID2D1Bitmap1>? _d2dTarget;
    private uint _width;
    private uint _height;

    public VideoPresenter(GpuAdapter adapter, nint window, uint videoWidth, uint videoHeight, uint width, uint height)
    {
        _width = Math.Max(width, 1);
        _height = Math.Max(height, 1);
        _device = D3D11Device.Create(adapter);
        try
        {
            _device.Object.GetImmediateContext(out var context);
            _context = new ComObject<ID3D11DeviceContext>(context);
            _videoDevice = _device.As<ID3D11VideoDevice>(throwOnError: true)!.Object;
            _videoContext = _context.As<ID3D11VideoContext>(throwOnError: true)!.Object;
            _device.As<IDXGIDevice1>()?.Object.SetMaximumFrameLatency(1);

            Functions.CreateDXGIFactory2(0, typeof(IDXGIFactory5).GUID, out var factoryPtr).ThrowOnError();
            using var factory = ComInterop.Wrap<IDXGIFactory5>(factoryPtr);
            var tearing = default(BOOL);
            var allowTearing = factory.Object.CheckFeatureSupport(DXGI_FEATURE.DXGI_FEATURE_PRESENT_ALLOW_TEARING, (nint)(&tearing), (uint)sizeof(BOOL)).IsSuccess && tearing;
            _swapChainFlags = allowTearing ? (uint)DXGI_SWAP_CHAIN_FLAG.DXGI_SWAP_CHAIN_FLAG_ALLOW_TEARING : 0;
            _presentFlags = allowTearing ? DXGI_PRESENT.DXGI_PRESENT_ALLOW_TEARING : 0;

            var desc = new DXGI_SWAP_CHAIN_DESC1
            {
                Width = _width,
                Height = _height,
                Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                BufferUsage = DXGI_USAGE.DXGI_USAGE_RENDER_TARGET_OUTPUT,
                BufferCount = BufferCount,
                Scaling = DXGI_SCALING.DXGI_SCALING_NONE,
                SwapEffect = DXGI_SWAP_EFFECT.DXGI_SWAP_EFFECT_FLIP_DISCARD,
                AlphaMode = DXGI_ALPHA_MODE.DXGI_ALPHA_MODE_IGNORE,
                Flags = _swapChainFlags,
            };
            var hwnd = new HWND(window);
            factory.Object.CreateSwapChainForHwnd(ComInterop.InterfacePointer(_device), hwnd, in desc, 0, null!, out var swapChain).ThrowOnError();
            _swapChain = new ComObject<IDXGISwapChain1>(swapChain);
            factory.Object.MakeWindowAssociation(hwnd, DXGI_MWA_FLAGS.DXGI_MWA_NO_ALT_ENTER | DXGI_MWA_FLAGS.DXGI_MWA_NO_WINDOW_CHANGES);

            SetVideoSize(videoWidth, videoHeight);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public ID3D11Device Device => _device.Object;

    /// <summary>True once the device is gone (a driver reset, update or crash); only a new presenter recovers.</summary>
    public bool DeviceLost => DeviceLoss.IsRemoved(_device.Object);

    /// <summary>
    /// Prepares for pictures of another size, from a new decoder. Views of the previous decoder's textures are
    /// released, so only pictures decoded after this can be presented.
    /// </summary>
    public void SetVideoSize(uint videoWidth, uint videoHeight)
    {
        ReleaseInputViews();
        if (videoWidth == _videoWidth && videoHeight == _videoHeight && _processor is not null)
            return;

        _outputView?.Dispose();
        _outputView = null;
        _processor?.Dispose();
        _enumerator?.Dispose();
        var content = new D3D11_VIDEO_PROCESSOR_CONTENT_DESC
        {
            InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT.D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE,
            InputWidth = videoWidth,
            InputHeight = videoHeight,
            OutputWidth = videoWidth,
            OutputHeight = videoHeight,
            Usage = D3D11_VIDEO_USAGE.D3D11_VIDEO_USAGE_OPTIMAL_SPEED,
        };
        _videoDevice.CreateVideoProcessorEnumerator(in content, out var enumerator).ThrowOnError();
        _enumerator = new ComObject<ID3D11VideoProcessorEnumerator>(enumerator);
        _videoDevice.CreateVideoProcessor(_enumerator.Object, 0, out var processor).ThrowOnError();
        _processor = new ComObject<ID3D11VideoProcessor>(processor);
        _videoWidth = videoWidth;
        _videoHeight = videoHeight;
        ConfigureProcessor();
        CreateOutputView();
    }

    /// <summary>Matches the back buffer to the window's client area.</summary>
    public void Resize(uint width, uint height)
    {
        width = Math.Max(width, 1);
        height = Math.Max(height, 1);
        if (width == _width && height == _height)
            return;

        // Every reference to the back buffers must go before they can be resized.
        _d2dContext?.Object.SetTarget(null!);
        _d2dTarget?.Dispose();
        _d2dTarget = null;
        _outputView?.Dispose();
        _outputView = null;
        _context.Object.ClearState();
        _context.Object.Flush();
        _swapChain.Object.ResizeBuffers(BufferCount, width, height, DXGI_FORMAT.DXGI_FORMAT_UNKNOWN, _swapChainFlags).ThrowOnError();
        _width = width;
        _height = height;
        CreateOutputView();
    }

    /// <summary>Converts, scales and presents one picture, with the overlay on top.</summary>
    public void Present(in DecodedPicture picture, IFrameOverlay? overlay)
    {
        _streams[0] = new D3D11_VIDEO_PROCESSOR_STREAM { Enable = true, pInputSurface = InputView(picture.Texture, picture.Subresource) };
        _videoContext.VideoProcessorBlt(_processor!.Object, _outputView!.Object, 0, 1, _streams).ThrowOnError();
        if (overlay is { IsVisible: true })
            DrawOverlay(overlay, clear: false);

        _swapChain.Object.Present(0, _presentFlags).ThrowOnError();
    }

    /// <summary>Presents black with the overlay on top, while there is no picture to show.</summary>
    public void PresentBlank(IFrameOverlay? overlay)
    {
        DrawOverlay(overlay, clear: true);
        _swapChain.Object.Present(0, _presentFlags).ThrowOnError();
    }

    private void DrawOverlay(IFrameOverlay? overlay, bool clear)
    {
        var context = D2DContext();
        context.BeginDraw();
        if (clear)
        {
            var black = new D3DCOLORVALUE { a = 1 };
            context.Clear((nint)(&black));
        }

        if (overlay is { IsVisible: true })
            overlay.Draw(context, _width, _height);

        context.EndDraw(0, 0).ThrowOnError();
    }

    /// <summary>A Direct2D context on this device that targets the back buffer, made on first use.</summary>
    private ID2D1DeviceContext D2DContext()
    {
        if (_d2dContext is null)
        {
            Functions.D2D1CreateFactory(D2D1_FACTORY_TYPE.D2D1_FACTORY_TYPE_SINGLE_THREADED, typeof(ID2D1Factory1).GUID, 0, out var factoryPtr).ThrowOnError();
            using var factory = ComInterop.Wrap<ID2D1Factory1>(factoryPtr);
            factory.Object.CreateDevice(_device.As<IDXGIDevice>(throwOnError: true)!.Object, out var device).ThrowOnError();
            using var d2dDevice = new ComObject<ID2D1Device>(device);
            d2dDevice.Object.CreateDeviceContext(D2D1_DEVICE_CONTEXT_OPTIONS.D2D1_DEVICE_CONTEXT_OPTIONS_NONE, out var context).ThrowOnError();
            _d2dContext = new ComObject<ID2D1DeviceContext>(context);
            _d2dContext.Object.SetTextAntialiasMode(D2D1_TEXT_ANTIALIAS_MODE.D2D1_TEXT_ANTIALIAS_MODE_GRAYSCALE);
        }

        if (_d2dTarget is null)
        {
            var iid = typeof(IDXGISurface).GUID;
            _swapChain.Object.GetBuffer(0, in iid, out var surfacePtr).ThrowOnError();
            using var surface = ComInterop.Wrap<IDXGISurface>(surfacePtr);
            var properties = new D2D1_BITMAP_PROPERTIES1
            {
                pixelFormat = new D2D1_PIXEL_FORMAT { format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM, alphaMode = D2D1_ALPHA_MODE.D2D1_ALPHA_MODE_IGNORE },
                dpiX = 96,
                dpiY = 96,
                bitmapOptions = D2D1_BITMAP_OPTIONS.D2D1_BITMAP_OPTIONS_TARGET | D2D1_BITMAP_OPTIONS.D2D1_BITMAP_OPTIONS_CANNOT_DRAW,
            };
            _d2dContext.Object.CreateBitmapFromDxgiSurface(surface.Object, (nint)(&properties), out var bitmap).ThrowOnError();
            _d2dTarget = new ComObject<ID2D1Bitmap1>(bitmap);
            _d2dContext.Object.SetTarget(_d2dTarget.Object);
        }

        return _d2dContext.Object;
    }

    private void ConfigureProcessor()
    {
        var processor = _processor!.Object;
        if (_videoContext is ID3D11VideoContext1 context1)
        {
            context1.VideoProcessorSetStreamColorSpace1(processor, 0, DXGI_COLOR_SPACE_TYPE.DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P709);
            context1.VideoProcessorSetOutputColorSpace1(processor, DXGI_COLOR_SPACE_TYPE.DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709);
        }

        // Driver enhancements such as noise reduction add latency and change the host's pixels.
        _videoContext.VideoProcessorSetStreamAutoProcessingMode(processor, 0, false);
        _videoContext.VideoProcessorSetStreamFrameFormat(processor, 0, D3D11_VIDEO_FRAME_FORMAT.D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
        var black = default(D3D11_VIDEO_COLOR);
        black.Anonymous.RGBA = new D3D11_VIDEO_COLOR_RGBA { A = 1 };
        _videoContext.VideoProcessorSetOutputBackgroundColor(processor, false, in black);
    }

    private void CreateOutputView()
    {
        // In D3D11 buffer 0 is always the current back buffer, so one view serves every present.
        var iid = typeof(ID3D11Texture2D).GUID;
        _swapChain.Object.GetBuffer(0, in iid, out var bufferPtr).ThrowOnError();
        using var buffer = ComInterop.Wrap<ID3D11Texture2D>(bufferPtr);
        var desc = new D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC { ViewDimension = D3D11_VPOV_DIMENSION.D3D11_VPOV_DIMENSION_TEXTURE2D };
        nint view;
        _videoDevice.CreateVideoProcessorOutputView(buffer.Object, _enumerator!.Object, in desc, (nint)(&view)).ThrowOnError();
        _outputView = ComInterop.Wrap<ID3D11VideoProcessorOutputView>(view);

        // The picture keeps its aspect ratio inside the back buffer.
        var target = new RECT { right = (int)_width, bottom = (int)_height };
        var source = new RECT { right = (int)_videoWidth, bottom = (int)_videoHeight };
        var (left, top, width, height) = StreamLayout.Fit((int)_width, (int)_height, (int)_videoWidth, (int)_videoHeight);
        var dest = new RECT { left = left, top = top, right = left + width, bottom = top + height };
        _videoContext.VideoProcessorSetOutputTargetRect(_processor!.Object, true, (nint)(&target));
        _videoContext.VideoProcessorSetStreamSourceRect(_processor.Object, 0, true, (nint)(&source));
        _videoContext.VideoProcessorSetStreamDestRect(_processor.Object, 0, true, (nint)(&dest));
    }

    /// <summary>The decoder reuses a small pool of textures, so each subresource gets one view for the stream's life.</summary>
    private nint InputView(nint texture, uint subresource)
    {
        if (!_inputViews.TryGetValue((texture, subresource), out var entry))
        {
            using var resource = ComInterop.Borrow<ID3D11Texture2D>(texture);
            var desc = new D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC { ViewDimension = D3D11_VPIV_DIMENSION.D3D11_VPIV_DIMENSION_TEXTURE2D };
            desc.Anonymous.Texture2D = new D3D11_TEX2D_VPIV { ArraySlice = subresource };
            nint created;
            _videoDevice.CreateVideoProcessorInputView(resource.Object, _enumerator!.Object, in desc, (nint)(&created)).ThrowOnError();
            entry = (ComInterop.Wrap<ID3D11VideoProcessorInputView>(created), created);
            _inputViews[(texture, subresource)] = entry;
        }

        return entry.Pointer;
    }

    private void ReleaseInputViews()
    {
        foreach (var entry in _inputViews.Values)
            entry.View.Dispose();

        _inputViews.Clear();
    }

    public void Dispose()
    {
        ReleaseInputViews();
        _d2dTarget?.Dispose();
        _d2dContext?.Dispose();
        _outputView?.Dispose();
        _processor?.Dispose();
        _enumerator?.Dispose();
        _swapChain?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
    }
}
