namespace Quadrant.Gpu;

public static class D3D12Resources
{
    public const uint AllSubresources = 0xFFFFFFFF;

    public static IComObject<ID3D12Resource> CreateBuffer(ID3D12Device device, ulong size, D3D12_HEAP_TYPE heapType, D3D12_RESOURCE_STATES initialState)
    {
        var desc = new D3D12_RESOURCE_DESC
        {
            Dimension = D3D12_RESOURCE_DIMENSION.D3D12_RESOURCE_DIMENSION_BUFFER,
            Width = size,
            Height = 1,
            DepthOrArraySize = 1,
            MipLevels = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_UNKNOWN,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Layout = D3D12_TEXTURE_LAYOUT.D3D12_TEXTURE_LAYOUT_ROW_MAJOR,
        };
        return Create(device, heapType, desc, initialState);
    }

    public static IComObject<ID3D12Resource> CreateTexture2D(
        ID3D12Device device,
        uint width,
        uint height,
        DXGI_FORMAT format,
        ushort arraySize = 1,
        D3D12_RESOURCE_FLAGS flags = D3D12_RESOURCE_FLAGS.D3D12_RESOURCE_FLAG_NONE,
        D3D12_RESOURCE_STATES initialState = D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_COMMON,
        D3D12_HEAP_FLAGS heapFlags = D3D12_HEAP_FLAGS.D3D12_HEAP_FLAG_NONE)
    {
        var desc = new D3D12_RESOURCE_DESC
        {
            Dimension = D3D12_RESOURCE_DIMENSION.D3D12_RESOURCE_DIMENSION_TEXTURE2D,
            Width = width,
            Height = height,
            DepthOrArraySize = arraySize,
            MipLevels = 1,
            Format = format,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Flags = flags,
        };
        return Create(device, D3D12_HEAP_TYPE.D3D12_HEAP_TYPE_DEFAULT, desc, initialState, heapFlags);
    }

    public static D3D12_RESOURCE_BARRIER Transition(nint resource, D3D12_RESOURCE_STATES before, D3D12_RESOURCE_STATES after, uint subresource = AllSubresources)
    {
        var barrier = new D3D12_RESOURCE_BARRIER { Type = D3D12_RESOURCE_BARRIER_TYPE.D3D12_RESOURCE_BARRIER_TYPE_TRANSITION };
        barrier.Anonymous.Transition = new D3D12_RESOURCE_TRANSITION_BARRIER
        {
            pResource = resource,
            Subresource = subresource,
            StateBefore = before,
            StateAfter = after,
        };
        return barrier;
    }

    /// <summary>Maps subresource 0 of a CPU-visible buffer for reading; pass <paramref name="readBytes"/> 0 to write only.</summary>
    public static unsafe nint Map(ID3D12Resource resource, ulong readBytes)
    {
        var range = new D3D12_RANGE { Begin = 0, End = (nuint)readBytes };
        nint data;
        resource.Map(0, (nint)(&range), (nint)(&data)).ThrowOnError();
        return data;
    }

    public static unsafe void Unmap(ID3D12Resource resource, ulong writtenBytes)
    {
        var range = new D3D12_RANGE { Begin = 0, End = (nuint)writtenBytes };
        resource.Unmap(0, (nint)(&range));
    }

    /// <inheritdoc cref="Map(ID3D12Resource, ulong)"/>
    /// <param name="resource">An ID3D12Resource pointer.</param>
    public static unsafe nint Map(nint resource, ulong readBytes)
    {
        var range = new D3D12_RANGE { Begin = 0, End = (nuint)readBytes };
        void* data;
        D3D12Vtable.Map(resource, 0, &range, &data).ThrowOnError();
        return (nint)data;
    }

    /// <param name="resource">An ID3D12Resource pointer.</param>
    public static unsafe void Unmap(nint resource, ulong writtenBytes)
    {
        var range = new D3D12_RANGE { Begin = 0, End = (nuint)writtenBytes };
        D3D12Vtable.Unmap(resource, 0, &range);
    }

    private static IComObject<ID3D12Resource> Create(
        ID3D12Device device,
        D3D12_HEAP_TYPE heapType,
        in D3D12_RESOURCE_DESC desc,
        D3D12_RESOURCE_STATES initialState,
        D3D12_HEAP_FLAGS heapFlags = D3D12_HEAP_FLAGS.D3D12_HEAP_FLAG_NONE)
    {
        var heap = new D3D12_HEAP_PROPERTIES { Type = heapType };
        device.CreateCommittedResource(heap, heapFlags, desc, initialState, 0, typeof(ID3D12Resource).GUID, out var resourcePtr).ThrowOnError();
        return ComInterop.Wrap<ID3D12Resource>(resourcePtr);
    }
}
