using System.Diagnostics;

namespace Quadrant.Gpu;

/// <summary>
/// Converts BGRA8 textures to NV12 (limited-range BT.709, 4:2:0) with a compute shader on its own compute queue. The
/// textures are registered up front; <see cref="Convert"/> records and submits one conversion without allocating and
/// returns the fence value on <see cref="Queue"/> that marks its completion. Up to <c>slots</c> conversions can be in
/// flight. Sources and targets stay in the COMMON state between conversions. Each conversion is timed on the GPU.
/// </summary>
public sealed unsafe class Nv12Converter : IDisposable
{
    private const uint ThreadGroupSize = 8;
    private const D3D12_COMMAND_LIST_TYPE ListType = D3D12_COMMAND_LIST_TYPE.D3D12_COMMAND_LIST_TYPE_COMPUTE;

    private readonly ID3D12Device _device;
    private readonly IComObject<ID3D12RootSignature> _rootSignature;
    private readonly IComObject<ID3D12PipelineState> _pipeline;
    private readonly IComObject<ID3D12DescriptorHeap> _heap;
    private readonly IComObject<ID3D12QueryHeap> _queries;
    private readonly IComObject<ID3D12Resource> _timestamps;
    private readonly nint _queriesPtr;
    private readonly nint _timestampsPtr;
    private readonly double _stopwatchTicksPerGpuTick;
    private readonly IComObject<ID3D12CommandAllocator>[] _allocators;
    private readonly IComObject<ID3D12GraphicsCommandList>[] _lists;
    private readonly nint[] _allocatorPtrs;
    private readonly nint[] _listPtrs;
    private readonly ulong[] _slotFences;
    private readonly nint[] _sources;
    private readonly nint[] _targets;
    private readonly D3D12_RESOURCE_BARRIER[] _barriers = new D3D12_RESOURCE_BARRIER[2];
    private readonly nint _rootSignaturePtr;
    private readonly nint _pipelinePtr;
    private readonly nint _heapPtr;
    private readonly ulong _gpuHeapStart;
    private readonly uint _descriptorSize;
    private readonly uint _width;
    private readonly uint _height;
    private int _slot;

    /// <param name="sources">ID3D12Resource pointers to B8G8R8A8_UNORM textures of the given size.</param>
    /// <param name="targets">ID3D12Resource pointers to NV12 textures made with <see cref="CreateTarget"/>.</param>
    public Nv12Converter(ID3D12Device device, uint width, uint height, ReadOnlySpan<nint> sources, ReadOnlySpan<nint> targets, int slots = 2)
    {
        if (width % 2 != 0 || height % 2 != 0)
            throw new ArgumentException("NV12 needs an even width and height.");

        if (!IsSupported(device))
            throw new NotSupportedException("This adapter cannot write NV12 textures from a compute shader.");

        _device = device;
        _width = width;
        _height = height;
        _sources = sources.ToArray();
        _targets = targets.ToArray();
        _allocators = new IComObject<ID3D12CommandAllocator>[slots];
        _lists = new IComObject<ID3D12GraphicsCommandList>[slots];
        _allocatorPtrs = new nint[slots];
        _listPtrs = new nint[slots];
        _slotFences = new ulong[slots];
        try
        {
            Queue = new D3D12Queue(device, ListType);

            var shader = LoadShader("Bgra8ToNv12");
            fixed (byte* bytecode = shader)
            {
                device.CreateRootSignature(0, (nint)bytecode, (nuint)shader.Length, typeof(ID3D12RootSignature).GUID, out var rootPtr).ThrowOnError();
                _rootSignature = ComInterop.Wrap<ID3D12RootSignature>(rootPtr);
                _rootSignaturePtr = ComInterop.InterfacePointer(_rootSignature);

                var pipelineDesc = new D3D12_COMPUTE_PIPELINE_STATE_DESC
                {
                    pRootSignature = _rootSignaturePtr,
                    CS = new D3D12_SHADER_BYTECODE { pShaderBytecode = (nint)bytecode, BytecodeLength = (nuint)shader.Length },
                };
                device.CreateComputePipelineState(pipelineDesc, typeof(ID3D12PipelineState).GUID, out var pipelinePtr).ThrowOnError();
                _pipeline = ComInterop.Wrap<ID3D12PipelineState>(pipelinePtr);
                _pipelinePtr = ComInterop.InterfacePointer(_pipeline);
            }

            // One SRV per source, then a luma and chroma UAV pair per target.
            var heapDesc = new D3D12_DESCRIPTOR_HEAP_DESC
            {
                Type = D3D12_DESCRIPTOR_HEAP_TYPE.D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV,
                NumDescriptors = (uint)(_sources.Length + (2 * _targets.Length)),
                Flags = D3D12_DESCRIPTOR_HEAP_FLAGS.D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE,
            };
            device.CreateDescriptorHeap(heapDesc, typeof(ID3D12DescriptorHeap).GUID, out var heapPtr).ThrowOnError();
            _heap = ComInterop.Wrap<ID3D12DescriptorHeap>(heapPtr);
            _heapPtr = ComInterop.InterfacePointer(_heap);
            _descriptorSize = device.GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE.D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
            _gpuHeapStart = D3D12Vtable.GetGpuDescriptorHandleForHeapStart(_heapPtr).ptr;
            CreateViews(D3D12Vtable.GetCpuDescriptorHandleForHeapStart(_heapPtr).ptr);

            // A start and an end timestamp per slot, resolved into 16 bytes per slot.
            var queryDesc = new D3D12_QUERY_HEAP_DESC { Type = D3D12_QUERY_HEAP_TYPE.D3D12_QUERY_HEAP_TYPE_TIMESTAMP, Count = (uint)(2 * slots) };
            device.CreateQueryHeap(queryDesc, typeof(ID3D12QueryHeap).GUID, out var queriesPtr).ThrowOnError();
            _queries = ComInterop.Wrap<ID3D12QueryHeap>(queriesPtr);
            _queriesPtr = ComInterop.InterfacePointer(_queries);
            _timestamps = D3D12Resources.CreateBuffer(device, (ulong)(16 * slots), D3D12_HEAP_TYPE.D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_COPY_DEST);
            _timestampsPtr = ComInterop.InterfacePointer(_timestamps);
            Queue.Queue.Object.GetTimestampFrequency(out var gpuFrequency).ThrowOnError();
            _stopwatchTicksPerGpuTick = (double)Stopwatch.Frequency / gpuFrequency;

            for (var i = 0; i < slots; i++)
            {
                device.CreateCommandAllocator(ListType, typeof(ID3D12CommandAllocator).GUID, out var allocatorPtr).ThrowOnError();
                _allocators[i] = ComInterop.Wrap<ID3D12CommandAllocator>(allocatorPtr);
                device.CreateCommandList(0, ListType, _allocators[i].Object, null, typeof(ID3D12GraphicsCommandList).GUID, out var listPtr).ThrowOnError();
                _lists[i] = ComInterop.Wrap<ID3D12GraphicsCommandList>(listPtr);
                _lists[i].Object.Close().ThrowOnError();
                _allocatorPtrs[i] = ComInterop.InterfacePointer(_allocators[i]);
                _listPtrs[i] = ComInterop.InterfacePointer(_lists[i]);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>The compute queue conversions run on; its fence marks their completion.</summary>
    public D3D12Queue Queue { get; }

    /// <summary>True when the device can write NV12 planes through typed UAVs.</summary>
    public static bool IsSupported(ID3D12Device device)
    {
        var support = new D3D12_FEATURE_DATA_FORMAT_SUPPORT { Format = DXGI_FORMAT.DXGI_FORMAT_NV12 };
        return device.CheckFeatureSupport(D3D12_FEATURE.D3D12_FEATURE_FORMAT_SUPPORT, (nint)(&support), (uint)sizeof(D3D12_FEATURE_DATA_FORMAT_SUPPORT)).IsSuccess &&
               (support.Support1 & D3D12_FORMAT_SUPPORT1.D3D12_FORMAT_SUPPORT1_TYPED_UNORDERED_ACCESS_VIEW) != 0;
    }

    /// <summary>An NV12 texture the converter can write and the video encoder can read, in the COMMON state.</summary>
    public static IComObject<ID3D12Resource> CreateTarget(ID3D12Device device, uint width, uint height) =>
        D3D12Resources.CreateTexture2D(device, width, height, DXGI_FORMAT.DXGI_FORMAT_NV12, flags: D3D12_RESOURCE_FLAGS.D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS);

    /// <summary>
    /// Converts source <paramref name="source"/> into target <paramref name="target"/> once
    /// <paramref name="waitFence"/> (an ID3D12Fence pointer, or 0) reaches <paramref name="waitValue"/>, and returns
    /// the <see cref="Queue"/> fence value that marks completion. The target must not be in use by other queues.
    /// </summary>
    public ulong Convert(int source, int target, nint waitFence = 0, ulong waitValue = 0)
    {
        var slot = _slot;
        _slot = (_slot + 1) % _listPtrs.Length;
        Queue.Wait(_slotFences[slot]);

        var allocator = _allocatorPtrs[slot];
        var list = _listPtrs[slot];
        D3D12Vtable.ResetAllocator(allocator).ThrowOnError();
        D3D12Vtable.ResetGraphicsList(list, allocator, _pipelinePtr).ThrowOnError();
        D3D12Vtable.EndQuery(list, _queriesPtr, D3D12_QUERY_TYPE.D3D12_QUERY_TYPE_TIMESTAMP, (uint)(2 * slot));

        _barriers[0] = D3D12Resources.Transition(_sources[source], D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE);
        _barriers[1] = D3D12Resources.Transition(_targets[target], D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        Barriers(list);

        var heap = _heapPtr;
        D3D12Vtable.SetDescriptorHeaps(list, 1, &heap);
        D3D12Vtable.SetComputeRootSignature(list, _rootSignaturePtr);
        var size = stackalloc uint[2] { _width, _height };
        D3D12Vtable.SetComputeRoot32BitConstants(list, 0, 2, size, 0);
        D3D12Vtable.SetComputeRootDescriptorTable(list, 1, Descriptor(source));
        D3D12Vtable.SetComputeRootDescriptorTable(list, 2, Descriptor(_sources.Length + (2 * target)));
        D3D12Vtable.Dispatch(list, DivideUp(_width / 2, ThreadGroupSize), DivideUp(_height / 2, ThreadGroupSize), 1);

        _barriers[0] = D3D12Resources.Transition(_sources[source], D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_COMMON);
        _barriers[1] = D3D12Resources.Transition(_targets[target], D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_UNORDERED_ACCESS, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_COMMON);
        Barriers(list);
        D3D12Vtable.EndQuery(list, _queriesPtr, D3D12_QUERY_TYPE.D3D12_QUERY_TYPE_TIMESTAMP, (uint)((2 * slot) + 1));
        D3D12Vtable.ResolveQueryData(list, _queriesPtr, D3D12_QUERY_TYPE.D3D12_QUERY_TYPE_TIMESTAMP, (uint)(2 * slot), 2, _timestampsPtr, (ulong)(16 * slot));
        D3D12Vtable.CloseGraphicsList(list).ThrowOnError();

        if (waitFence != 0)
            Queue.WaitOnGpu(waitFence, waitValue);

        return _slotFences[slot] = Queue.Execute(list);
    }

    /// <summary>
    /// GPU time of the conversion that <paramref name="fenceValue"/> marks, in <see cref="Stopwatch"/> ticks; -1 while it
    /// is still running or once its slot has been reused. It does not wait, so another thread can call it.
    /// </summary>
    public long GpuTicks(ulong fenceValue)
    {
        var slot = Array.IndexOf(_slotFences, fenceValue);
        if (slot < 0 || Queue.CompletedValue < fenceValue)
            return -1;

        var timestamps = (ulong*)D3D12Resources.Map(_timestampsPtr, (ulong)(16 * _slotFences.Length));
        var ticks = timestamps[(2 * slot) + 1] - timestamps[2 * slot];
        D3D12Resources.Unmap(_timestampsPtr, 0);
        return (long)(ticks * _stopwatchTicksPerGpuTick);
    }

    private void Barriers(nint list)
    {
        fixed (D3D12_RESOURCE_BARRIER* barriers = _barriers)
            D3D12Vtable.GraphicsResourceBarrier(list, (uint)_barriers.Length, barriers);
    }

    private D3D12_GPU_DESCRIPTOR_HANDLE Descriptor(int index) => new(_gpuHeapStart + ((ulong)index * _descriptorSize));

    private void CreateViews(nuint cpuStart)
    {
        var index = 0;
        foreach (var source in _sources)
        {
            var srv = new D3D12_SHADER_RESOURCE_VIEW_DESC
            {
                Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
                ViewDimension = D3D12_SRV_DIMENSION.D3D12_SRV_DIMENSION_TEXTURE2D,
                Shader4ComponentMapping = 0x1688, // D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING
            };
            srv.Anonymous.Texture2D.MipLevels = 1;
            using var resource = ComInterop.Wrap<ID3D12Resource>(AddRef(source));
            _device.CreateShaderResourceView(resource.Object, (nint)(&srv), new D3D12_CPU_DESCRIPTOR_HANDLE(cpuStart + ((nuint)index++ * _descriptorSize)));
        }

        foreach (var target in _targets)
        {
            using var resource = ComInterop.Wrap<ID3D12Resource>(AddRef(target));
            for (uint plane = 0; plane < 2; plane++)
            {
                var uav = new D3D12_UNORDERED_ACCESS_VIEW_DESC
                {
                    Format = plane == 0 ? DXGI_FORMAT.DXGI_FORMAT_R8_UNORM : DXGI_FORMAT.DXGI_FORMAT_R8G8_UNORM,
                    ViewDimension = D3D12_UAV_DIMENSION.D3D12_UAV_DIMENSION_TEXTURE2D,
                };
                uav.Anonymous.Texture2D.PlaneSlice = plane;
                _device.CreateUnorderedAccessView(resource.Object, null, (nint)(&uav), new D3D12_CPU_DESCRIPTOR_HANDLE(cpuStart + ((nuint)index++ * _descriptorSize)));
            }
        }
    }

    private static nint AddRef(nint unknown)
    {
        Marshal.AddRef(unknown);
        return unknown;
    }

    private static uint DivideUp(uint value, uint divisor) => (value + divisor - 1) / divisor;

    private static byte[] LoadShader(string name)
    {
        using var stream = typeof(Nv12Converter).Assembly.GetManifestResourceStream($"Quadrant.Gpu.Shaders.{name}.cso")
            ?? throw new InvalidOperationException($"Shader {name} is not embedded.");
        var bytecode = new byte[stream.Length];
        stream.ReadExactly(bytecode);
        return bytecode;
    }

    public void Dispose()
    {
        Queue?.WaitIdle();
        foreach (var list in _lists)
            list?.Dispose();

        foreach (var allocator in _allocators)
            allocator?.Dispose();

        _heap?.Dispose();
        _queries?.Dispose();
        _timestamps?.Dispose();
        _pipeline?.Dispose();
        _rootSignature?.Dispose();
        Queue?.Dispose();
    }
}
