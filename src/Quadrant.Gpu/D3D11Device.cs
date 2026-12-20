namespace Quadrant.Gpu;

/// <summary>Creates D3D11 devices for APIs that only accept D3D11, such as Media Foundation transforms and capture.</summary>
public static unsafe class D3D11Device
{
    /// <summary>
    /// Creates a video-capable device on the given adapter. Media Foundation needs it multithread-protected; a device
    /// used from one thread at a time can skip the lock on every call.
    /// </summary>
    public static IComObject<ID3D11Device> Create(GpuAdapter adapter, bool multithreadProtected = true)
    {
        Functions.CreateDXGIFactory2(0, typeof(IDXGIFactory4).GUID, out var factoryPtr).ThrowOnError();
        using var factory = ComInterop.Wrap<IDXGIFactory4>(factoryPtr);
        factory.Object.EnumAdapterByLuid(adapter.Luid, typeof(IDXGIAdapter).GUID, out var adapterPtr).ThrowOnError();
        using var dxgiAdapter = ComInterop.Wrap<IDXGIAdapter>(adapterPtr);

        nint devicePtr;
        Functions.D3D11CreateDevice(
            dxgiAdapter.Object,
            D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_UNKNOWN,
            HMODULE.Null,
            D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_VIDEO_SUPPORT | D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            0,
            0,
            Constants.D3D11_SDK_VERSION,
            (nint)(&devicePtr),
            0,
            0).ThrowOnError();

        var device = ComInterop.Wrap<ID3D11Device>(devicePtr);
        if (multithreadProtected)
            device.As<ID3D10Multithread>()?.Object.SetMultithreadProtected(true);

        return device;
    }

    /// <summary>Creates an NV12 texture filled from tightly packed luma and interleaved chroma planes.</summary>
    public static IComObject<ID3D11Texture2D> CreateNv12Texture(ID3D11Device device, uint width, uint height, ReadOnlySpan<byte> luma, ReadOnlySpan<byte> chroma)
    {
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = width,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_NV12,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
        };

        // NV12 initial data is one allocation: the chroma plane follows the luma rows at the same pitch.
        var planes = new byte[luma.Length + chroma.Length];
        luma.CopyTo(planes);
        chroma.CopyTo(planes.AsSpan(luma.Length));

        nint texturePtr;
        fixed (byte* data = planes)
        {
            var initial = new D3D11_SUBRESOURCE_DATA { pSysMem = (nint)data, SysMemPitch = width };
            device.CreateTexture2D(desc, (nint)(&initial), (nint)(&texturePtr)).ThrowOnError();
        }

        return ComInterop.Wrap<ID3D11Texture2D>(texturePtr);
    }
}
