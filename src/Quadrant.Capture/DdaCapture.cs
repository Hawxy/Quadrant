using System.Diagnostics;

namespace Quadrant.Capture;

/// <param name="Slot">Index into <see cref="DdaCapture.Textures"/> that holds the image.</param>
/// <param name="FenceValue">Value <see cref="DdaCapture.FencePointer"/> reaches once the image is in the texture.</param>
/// <param name="PresentTimestamp">Stopwatch timestamp of the latest present in this image (DXGI LastPresentTime).</param>
/// <param name="AcquiredTimestamp">Stopwatch timestamp at which AcquireNextFrame returned it.</param>
/// <param name="AccumulatedFrames">Presents folded into this image since the previous one; above 1 means frames were missed.</param>
public readonly record struct CapturedFrame(int Slot, ulong FenceValue, long PresentTimestamp, long AcquiredTimestamp, uint AccumulatedFrames);

/// <summary>
/// Desktop Duplication capture of one output into D3D12. Each new desktop image is copied, on a D3D11 device on the same
/// adapter, into one of a ring of B8G8R8A8 textures shared with D3D12; a shared fence marks when each copy is done.
/// <see cref="TryAcquire"/> does not allocate. HDR desktops are captured as SDR.
/// </summary>
public sealed unsafe class DdaCapture : IDisposable
{
    private const int WaitTimeout = unchecked((int)0x887A0027);
    private const int AccessLost = unchecked((int)0x887A0026);
    private const uint GenericAll = 0x10000000;

    private static readonly Guid Texture2DIid = typeof(ID3D11Texture2D).GUID;

    private readonly IComObject<ID3D11Device> _d3d11;
    private readonly IComObject<ID3D11DeviceContext4> _context;
    private readonly IComObject<IDXGIOutput1> _output;
    private readonly IComObject<ID3D12Resource>[] _textures;
    private readonly IComObject<ID3D11Texture2D>[] _sharedTextures;
    private readonly IComObject<ID3D12Fence> _fence;
    private readonly IComObject<ID3D11Fence> _sharedFence;
    private readonly nint[] _texturePtrs;
    private readonly nint[] _sharedTexturePtrs;
    private readonly D3D12Queue?[] _readers;
    private readonly ulong[] _readerValues;
    private readonly nint _contextPtr;
    private readonly nint _sharedFencePtr;
    private IComObject<IDXGIOutputDuplication>? _duplication;
    private nint _duplicationPtr;
    private ulong _fenceValue;
    private int _next;

    /// <param name="output">Index of the output among the adapter's outputs.</param>
    /// <param name="ringSize">Shared textures to rotate through, so a copy can proceed while the previous image is read.</param>
    public DdaCapture(GpuAdapter adapter, ID3D12Device device, int output = 0, int ringSize = 2)
    {
        _textures = new IComObject<ID3D12Resource>[ringSize];
        _sharedTextures = new IComObject<ID3D11Texture2D>[ringSize];
        _texturePtrs = new nint[ringSize];
        _sharedTexturePtrs = new nint[ringSize];
        _readers = new D3D12Queue?[ringSize];
        _readerValues = new ulong[ringSize];
        try
        {
            _d3d11 = D3D11Device.Create(adapter);
            _d3d11.Object.GetImmediateContext(out var context);
            _context = new ComObject<ID3D11DeviceContext4>((ID3D11DeviceContext4)context);
            _contextPtr = ComInterop.InterfacePointer(_context);

            _output = OpenOutput(adapter, output);
            _output.Object.GetDesc(out var outputDesc).ThrowOnError();
            OutputName = outputDesc.DeviceName.ToString().TrimEnd('\0');
            OpenDuplication().ThrowOnError();
            // ModeDesc.Format is the desktop's own format (R16G16B16A16_FLOAT on HDR); the frames are B8G8R8A8.
            _duplication!.Object.GetDesc(out var desc);
            Width = desc.ModeDesc.Width;
            Height = desc.ModeDesc.Height;
            RefreshRate = desc.ModeDesc.RefreshRate.Denominator == 0 ? 0 : (double)desc.ModeDesc.RefreshRate.Numerator / desc.ModeDesc.RefreshRate.Denominator;

            var device1 = (ID3D11Device1)_d3d11.Object;
            for (var i = 0; i < ringSize; i++)
            {
                // D3D11 opens a shared D3D12 texture only if it allows render target use.
                _textures[i] = D3D12Resources.CreateTexture2D(
                    device,
                    Width,
                    Height,
                    DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                    flags: D3D12_RESOURCE_FLAGS.D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET,
                    heapFlags: D3D12_HEAP_FLAGS.D3D12_HEAP_FLAG_SHARED);
                _texturePtrs[i] = ComInterop.InterfacePointer(_textures[i]);
                var handle = SharedHandle(device, _textures[i].Object);
                try
                {
                    device1.OpenSharedResource1(handle, Texture2DIid, out var sharedPtr).ThrowOnError();
                    _sharedTextures[i] = ComInterop.Wrap<ID3D11Texture2D>(sharedPtr);
                    _sharedTexturePtrs[i] = ComInterop.InterfacePointer(_sharedTextures[i]);
                }
                finally
                {
                    Functions.CloseHandle(handle);
                }
            }

            device.CreateFence(0, D3D12_FENCE_FLAGS.D3D12_FENCE_FLAG_SHARED, typeof(ID3D12Fence).GUID, out var fencePtr).ThrowOnError();
            _fence = ComInterop.Wrap<ID3D12Fence>(fencePtr);
            FencePointer = ComInterop.InterfacePointer(_fence);
            var fenceHandle = SharedHandle(device, _fence.Object);
            try
            {
                ((ID3D11Device5)_d3d11.Object).OpenSharedFence(fenceHandle, typeof(ID3D11Fence).GUID, out var sharedFencePtr).ThrowOnError();
                _sharedFence = ComInterop.Wrap<ID3D11Fence>(sharedFencePtr);
                _sharedFencePtr = ComInterop.InterfacePointer(_sharedFence);
            }
            finally
            {
                Functions.CloseHandle(fenceHandle);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string OutputName { get; } = "";

    public uint Width { get; }

    public uint Height { get; }

    public double RefreshRate { get; }

    /// <summary>Presented images skipped because nothing on the output changed.</summary>
    public long UnchangedImages { get; private set; }

    /// <summary>True once the output came back from a lost duplication at another size; recreate the capture to continue.</summary>
    public bool SizeChanged { get; private set; }

    /// <summary>ID3D12Resource pointers of the shared B8G8R8A8_UNORM textures, in the COMMON state.</summary>
    public ReadOnlySpan<nint> Textures => _texturePtrs;

    /// <summary>The ID3D12Fence pointer that D3D12 work reading a captured image waits on.</summary>
    public nint FencePointer { get; }

    /// <summary>Records that <paramref name="queue"/> reads texture <paramref name="slot"/> until its fence reaches <paramref name="fenceValue"/>; the next copy into that texture waits for it.</summary>
    public void SetReader(int slot, D3D12Queue queue, ulong fenceValue)
    {
        _readers[slot] = queue;
        _readerValues[slot] = fenceValue;
    }

    /// <summary>
    /// Waits up to <paramref name="timeoutMilliseconds"/> for a new desktop image and starts copying it into the next
    /// shared texture. Returns false on a timeout, when only the pointer or nothing at all changed, or after the duplication was lost (it
    /// is reopened on the next call, for example after a switch to the secure desktop), and from then on if the output
    /// came back at another size (<see cref="SizeChanged"/>).
    /// </summary>
    public bool TryAcquire(uint timeoutMilliseconds, out CapturedFrame frame)
    {
        frame = default;
        if (SizeChanged)
            return false;

        // Reopening fails while the output is unavailable, for example on the secure desktop or during a mode change.
        if (_duplicationPtr == 0)
        {
            if (OpenDuplication().IsError)
            {
                Thread.Sleep((int)Math.Min(timeoutMilliseconds, 100));
                return false;
            }

            _duplication!.Object.GetDesc(out var desc);
            if (desc.ModeDesc.Width != Width || desc.ModeDesc.Height != Height)
            {
                SizeChanged = true;
                return false;
            }
        }

        DXGI_OUTDUPL_FRAME_INFO info;
        nint resource;
        var hr = DxgiVtable.AcquireNextFrame(_duplicationPtr, timeoutMilliseconds, &info, &resource);
        var acquired = Stopwatch.GetTimestamp();
        if (hr == WaitTimeout)
            return false;

        if (hr == AccessLost)
        {
            CloseDuplication();
            return false;
        }

        hr.ThrowOnError();
        try
        {
            if (info.LastPresentTime == 0)
                return false;

            // DWM presents every output on each composition; an image without dirty or move rectangles is unchanged.
            if (info.TotalMetadataBufferSize == 0)
            {
                UnchangedImages++;
                return false;
            }

            ComInterop.QueryInterface(resource, Texture2DIid, out var texture).ThrowOnError();
            var slot = _next;
            _next = (_next + 1) % _texturePtrs.Length;
            _readers[slot]?.Wait(_readerValues[slot]);

            D3D11Vtable.CopyResource(_contextPtr, _sharedTexturePtrs[slot], texture);
            ComInterop.Release(texture);
            D3D11Vtable.Signal(_contextPtr, _sharedFencePtr, ++_fenceValue).ThrowOnError();
            D3D11Vtable.Flush(_contextPtr);
            frame = new CapturedFrame(slot, _fenceValue, info.LastPresentTime, acquired, info.AccumulatedFrames);
            return true;
        }
        finally
        {
            ComInterop.Release(resource);
            DxgiVtable.ReleaseFrame(_duplicationPtr);
        }
    }

    private static IComObject<IDXGIOutput1> OpenOutput(GpuAdapter adapter, int index)
    {
        Functions.CreateDXGIFactory2(0, typeof(IDXGIFactory4).GUID, out var factoryPtr).ThrowOnError();
        using var factory = ComInterop.Wrap<IDXGIFactory4>(factoryPtr);
        factory.Object.EnumAdapterByLuid(adapter.Luid, typeof(IDXGIAdapter).GUID, out var adapterPtr).ThrowOnError();
        using var dxgiAdapter = ComInterop.Wrap<IDXGIAdapter>(adapterPtr);
        dxgiAdapter.Object.EnumOutputs((uint)index, out var output).ThrowOnError();
        return new ComObject<IDXGIOutput1>((IDXGIOutput1)output);
    }

    private static HANDLE SharedHandle(ID3D12Device device, ID3D12DeviceChild child)
    {
        device.CreateSharedHandle(child, 0, GenericAll, PWSTR.Null, out var handle).ThrowOnError();
        return handle;
    }

    // Asking for B8G8R8A8 alone makes DXGI convert HDR desktops to SDR. DuplicateOutput1 requires a per-monitor DPI
    // aware caller, so the thread is made aware for the call.
    private HRESULT OpenDuplication()
    {
        var device = ComInterop.InterfacePointer(_d3d11);
        HRESULT hr;
        IDXGIOutputDuplication duplication;
        if (_output.Object is IDXGIOutput5 output5)
        {
            var previous = Functions.SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
            try
            {
                hr = output5.DuplicateOutput1(device, 0, 1, [DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM], out duplication);
            }
            finally
            {
                Functions.SetThreadDpiAwarenessContext(previous);
            }
        }
        else
        {
            hr = _output.Object.DuplicateOutput(device, out duplication);
        }

        if (hr.IsSuccess)
        {
            _duplication = new ComObject<IDXGIOutputDuplication>(duplication);
            _duplicationPtr = ComInterop.InterfacePointer(_duplication);
        }

        return hr;
    }

    private void CloseDuplication()
    {
        _duplication?.Dispose();
        _duplication = null;
        _duplicationPtr = 0;
    }

    public void Dispose()
    {
        CloseDuplication();
        _sharedFence?.Dispose();
        _fence?.Dispose();
        foreach (var texture in _sharedTextures)
            texture?.Dispose();

        foreach (var texture in _textures)
            texture?.Dispose();

        _output?.Dispose();
        _context?.Dispose();
        _d3d11?.Dispose();
    }

    /// <summary>IDXGIOutputDuplication slots: IUnknown 0-2, IDXGIObject 3-6.</summary>
    private static class DxgiVtable
    {
        private static void* Slot(nint obj, int index) => (*(void***)obj)[index];

        public static HRESULT AcquireNextFrame(nint duplication, uint timeout, DXGI_OUTDUPL_FRAME_INFO* info, nint* resource) =>
            ((delegate* unmanaged[Stdcall]<nint, uint, DXGI_OUTDUPL_FRAME_INFO*, nint*, int>)Slot(duplication, 8))(duplication, timeout, info, resource);

        public static HRESULT ReleaseFrame(nint duplication) =>
            ((delegate* unmanaged[Stdcall]<nint, int>)Slot(duplication, 14))(duplication);
    }

    /// <summary>ID3D11DeviceContext4 slots: IUnknown 0-2, ID3D11DeviceChild 3-6, then ID3D11DeviceContext from 7.</summary>
    private static class D3D11Vtable
    {
        private static void* Slot(nint obj, int index) => (*(void***)obj)[index];

        public static void CopyResource(nint context, nint destination, nint source) =>
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Slot(context, 47))(context, destination, source);

        public static void Flush(nint context) =>
            ((delegate* unmanaged[Stdcall]<nint, void>)Slot(context, 111))(context);

        public static HRESULT Signal(nint context, nint fence, ulong value) =>
            ((delegate* unmanaged[Stdcall]<nint, nint, ulong, int>)Slot(context, 147))(context, fence, value);
    }
}
