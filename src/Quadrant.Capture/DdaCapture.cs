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
    private const int InvalidCall = unchecked((int)0x887A0001);
    private const int AccessDenied = unchecked((int)0x80070005);
    private const int DxgiAccessDenied = unchecked((int)0x887A002B);
    private const int NotCurrentlyAvailable = unchecked((int)0x887A0022);
    private const int SessionDisconnected = unchecked((int)0x887A0028);
    private const uint GenericAll = 0x10000000;

    // An output that cannot be duplicated again for this long, other than for a secure desktop, has gone.
    private static readonly long LostAfter = 3 * Stopwatch.Frequency;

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
    private readonly InputDesktop _desktop = new();
    private IComObject<IDXGIOutputDuplication>? _duplication;
    private nint _duplicationPtr;
    private ulong _fenceValue;
    private int _next;
    private long _unavailableSince;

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
            // Only the capture thread uses the device once it is made.
            _d3d11 = D3D11Device.Create(adapter, multithreadProtected: false);

            // The copy runs ahead of other processes' work in the same scheduling class. Above 0 needs the privilege
            // GpuScheduling enables, and fails quietly without it.
            if (GpuScheduling.CanRaiseThreadPriority)
                _d3d11.As<IDXGIDevice>()?.Object.SetGPUThreadPriority(7);

            _d3d11.Object.GetImmediateContext(out var context);
            _context = new ComObject<ID3D11DeviceContext4>((ID3D11DeviceContext4)context);
            _contextPtr = ComInterop.InterfacePointer(_context);

            _output = OpenOutput(adapter, output);
            _output.Object.GetDesc(out var outputDesc).ThrowOnError();
            OutputName = outputDesc.DeviceName.ToString().TrimEnd('\0');
            // While a desktop this process cannot open has input, the capture thread opens the duplication later.
            var opened = OpenDuplication();
            if (opened.IsSuccess)
            {
                _duplication!.Object.GetDesc(out var desc);
                (Width, Height, RefreshRate) = ModeOf(desc);
            }
            else
            {
                var r = outputDesc.DesktopCoordinates;
                (Width, Height, RefreshRate) = ((uint)(r.right - r.left), (uint)(r.bottom - r.top), DisplayOutputs.RefreshRateOf(OutputName));
                _unavailableSince = Stopwatch.GetTimestamp();
            }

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

    /// <summary>True once the output came back from a lost duplication at another size or refresh rate; recreate the capture to continue.</summary>
    public bool ModeChanged { get; private set; }

    /// <summary>True once the output could not be duplicated for a few seconds for a reason other than a secure desktop, as after it was unplugged.</summary>
    public bool OutputLost { get; private set; }

    /// <summary>Stopwatch timestamp since which the output cannot be duplicated, or 0 while it can.</summary>
    public long UnavailableSince => Volatile.Read(ref _unavailableSince);

    /// <summary>The output is unavailable because a desktop this process cannot open has input, such as a UAC prompt or the lock screen for a process that is not SYSTEM.</summary>
    public bool SecureDesktop { get; private set; }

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
    /// is reopened on the next call, on whichever desktop has input then), and from then on if the output came back in
    /// another mode (<see cref="ModeChanged"/>) or did not come back (<see cref="OutputLost"/>). Call it from one thread,
    /// which it moves to the input desktop.
    /// </summary>
    public bool TryAcquire(uint timeoutMilliseconds, out CapturedFrame frame)
    {
        frame = default;
        if (ModeChanged || OutputLost)
            return false;

        if (_duplicationPtr == 0 && !Reopen(timeoutMilliseconds))
            return false;

        DXGI_OUTDUPL_FRAME_INFO info;
        nint resource;
        var hr = DxgiVtable.AcquireNextFrame(_duplicationPtr, timeoutMilliseconds, &info, &resource);
        var acquired = Stopwatch.GetTimestamp();
        if (hr == WaitTimeout)
            return false;

        // A duplication that lost access while a frame was held reports the frame as unreleased instead.
        if (hr == AccessLost || hr == InvalidCall)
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

            // A desktop switch, such as to the lock screen, between acquiring and releasing loses the duplication.
            if (DxgiVtable.ReleaseFrame(_duplicationPtr) == AccessLost)
                CloseDuplication();
        }
    }

    /// <summary>
    /// Opens the duplication again on the input desktop. It fails while a secure desktop this process cannot open has
    /// input, during a mode change, and for good once the output is gone.
    /// </summary>
    private bool Reopen(uint timeoutMilliseconds)
    {
        var desktop = _desktop.Follow();
        var hr = OpenDuplication();
        if (hr.IsError)
        {
            var now = Stopwatch.GetTimestamp();
            if (_unavailableSince == 0)
                Volatile.Write(ref _unavailableSince, now);

            SecureDesktop = desktop == DesktopSwitch.Denied || hr.Value is AccessDenied or DxgiAccessDenied;
            if (!SecureDesktop && hr.Value is not (NotCurrentlyAvailable or SessionDisconnected) && now - _unavailableSince > LostAfter)
                OutputLost = true;

            Thread.Sleep((int)Math.Min(timeoutMilliseconds, 100));
            return false;
        }

        Volatile.Write(ref _unavailableSince, 0);
        SecureDesktop = false;
        _duplication!.Object.GetDesc(out var desc);
        var (width, height, refreshRate) = ModeOf(desc);
        if (width != Width || height != Height || Math.Abs(refreshRate - RefreshRate) > 0.5)
        {
            ModeChanged = true;
            return false;
        }

        return true;
    }

    // ModeDesc.Format is the desktop's own format (R16G16B16A16_FLOAT on HDR); the frames are B8G8R8A8.
    private static (uint Width, uint Height, double RefreshRate) ModeOf(in DXGI_OUTDUPL_DESC desc)
    {
        var rate = desc.ModeDesc.RefreshRate;
        return (desc.ModeDesc.Width, desc.ModeDesc.Height, rate.Denominator == 0 ? 0 : (double)rate.Numerator / rate.Denominator);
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
    // aware caller, so the thread is made aware for the call. Throws when the device is lost, which reopening cannot fix.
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
        else if (DeviceLoss.IsLost(hr))
        {
            hr.ThrowOnError();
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
        _desktop.Dispose();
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
