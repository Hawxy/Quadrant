namespace Quadrant.Gpu;

/// <summary>
/// Copies whole 2D textures between CPU memory and the GPU through a copy queue, for setup and diagnostics. Each call
/// waits for the copy. CPU data holds every plane in order (for NV12, luma then interleaved chroma) with tightly packed
/// rows. Textures must be in the COMMON state.
/// </summary>
public sealed unsafe class TextureCopier : IDisposable
{
    private const D3D12_COMMAND_LIST_TYPE ListType = D3D12_COMMAND_LIST_TYPE.D3D12_COMMAND_LIST_TYPE_COPY;

    private readonly ID3D12Device _device;
    private readonly D3D12Queue _queue;
    private readonly IComObject<ID3D12CommandAllocator> _allocator;
    private readonly IComObject<ID3D12GraphicsCommandList> _commandList;
    private IComObject<ID3D12Resource>? _upload;
    private IComObject<ID3D12Resource>? _readback;

    public TextureCopier(ID3D12Device device)
    {
        _device = device;
        _queue = new D3D12Queue(device, ListType, D3D12_COMMAND_QUEUE_PRIORITY.D3D12_COMMAND_QUEUE_PRIORITY_NORMAL);
        device.CreateCommandAllocator(ListType, typeof(ID3D12CommandAllocator).GUID, out var allocatorPtr).ThrowOnError();
        _allocator = ComInterop.Wrap<ID3D12CommandAllocator>(allocatorPtr);
        device.CreateCommandList(0, ListType, _allocator.Object, null, typeof(ID3D12GraphicsCommandList).GUID, out var listPtr).ThrowOnError();
        _commandList = ComInterop.Wrap<ID3D12GraphicsCommandList>(listPtr);
        _commandList.Object.Close().ThrowOnError();
    }

    /// <summary>Bytes of CPU data for every plane of <paramref name="texture"/> (an ID3D12Resource pointer).</summary>
    public int SizeOf(nint texture)
    {
        var planes = stackalloc Plane[2];
        return Layout(texture, planes).Bytes;
    }

    /// <param name="texture">An ID3D12Resource pointer.</param>
    public void Upload(nint texture, ReadOnlySpan<byte> data)
    {
        var planes = stackalloc Plane[2];
        var (count, bytes, staging) = Layout(texture, planes);
        if (data.Length != bytes)
            throw new ArgumentException($"Expected {bytes} bytes of plane data, got {data.Length}.", nameof(data));

        var buffer = Buffer(ref _upload, staging, D3D12_HEAP_TYPE.D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_GENERIC_READ);
        var mapped = (byte*)D3D12Resources.Map(buffer, 0);
        var offset = 0;
        for (var p = 0; p < count; p++)
        {
            ref var plane = ref planes[p];
            for (var row = 0; row < plane.Rows; row++)
                data.Slice(offset + (row * plane.RowBytes), plane.RowBytes).CopyTo(new Span<byte>(mapped + plane.Footprint.Offset + ((long)row * plane.Footprint.Footprint.RowPitch), plane.RowBytes));

            offset += plane.RowBytes * plane.Rows;
        }

        D3D12Resources.Unmap(buffer, staging);
        Copy(texture, buffer, planes, count, toTexture: true);
    }

    /// <param name="texture">An ID3D12Resource pointer.</param>
    public void Download(nint texture, Span<byte> data)
    {
        var planes = stackalloc Plane[2];
        var (count, bytes, staging) = Layout(texture, planes);
        if (data.Length != bytes)
            throw new ArgumentException($"Expected room for {bytes} bytes of plane data, got {data.Length}.", nameof(data));

        var buffer = Buffer(ref _readback, staging, D3D12_HEAP_TYPE.D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_COPY_DEST);
        Copy(texture, buffer, planes, count, toTexture: false);

        var mapped = (byte*)D3D12Resources.Map(buffer, staging);
        var offset = 0;
        for (var p = 0; p < count; p++)
        {
            ref var plane = ref planes[p];
            for (var row = 0; row < plane.Rows; row++)
                new ReadOnlySpan<byte>(mapped + plane.Footprint.Offset + ((long)row * plane.Footprint.Footprint.RowPitch), plane.RowBytes).CopyTo(data.Slice(offset + (row * plane.RowBytes), plane.RowBytes));

            offset += plane.RowBytes * plane.Rows;
        }

        D3D12Resources.Unmap(buffer, 0);
    }

    private (int Count, int Bytes, ulong Staging) Layout(nint texture, Plane* planes)
    {
        var desc = D3D12Vtable.GetResourceDesc(texture);
        var count = desc.Format == DXGI_FORMAT.DXGI_FORMAT_NV12 ? 2 : 1;
        var footprints = stackalloc D3D12_PLACED_SUBRESOURCE_FOOTPRINT[2];
        var rows = stackalloc uint[2];
        var rowBytes = stackalloc ulong[2];
        ulong total;
        _device.GetCopyableFootprints(desc, 0, (uint)count, 0, (nint)footprints, (nint)rows, (nint)rowBytes, (nint)(&total));

        var bytes = 0;
        for (var p = 0; p < count; p++)
        {
            planes[p] = new Plane { Footprint = footprints[p], Rows = (int)rows[p], RowBytes = (int)rowBytes[p] };
            bytes += (int)rows[p] * (int)rowBytes[p];
        }

        return (count, bytes, total);
    }

    private nint Buffer(ref IComObject<ID3D12Resource>? buffer, ulong size, D3D12_HEAP_TYPE heap, D3D12_RESOURCE_STATES state)
    {
        if (buffer is null || D3D12Vtable.GetResourceDesc(ComInterop.InterfacePointer(buffer)).Width < size)
        {
            buffer?.Dispose();
            buffer = D3D12Resources.CreateBuffer(_device, size, heap, state);
        }

        return ComInterop.InterfacePointer(buffer);
    }

    private void Copy(nint texture, nint buffer, Plane* planes, int count, bool toTexture)
    {
        _allocator.Object.Reset().ThrowOnError();
        var list = _commandList.Object;
        list.Reset(_allocator.Object, null).ThrowOnError();
        for (var p = 0; p < count; p++)
        {
            var subresource = new D3D12_TEXTURE_COPY_LOCATION { pResource = texture, Type = D3D12_TEXTURE_COPY_TYPE.D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX };
            subresource.Anonymous.SubresourceIndex = (uint)p;
            var placed = new D3D12_TEXTURE_COPY_LOCATION { pResource = buffer, Type = D3D12_TEXTURE_COPY_TYPE.D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT };
            placed.Anonymous.PlacedFootprint = planes[p].Footprint;
            if (toTexture)
                list.CopyTextureRegion(subresource, 0, 0, 0, placed, 0);
            else
                list.CopyTextureRegion(placed, 0, 0, 0, subresource, 0);
        }

        list.Close().ThrowOnError();
        _queue.Wait(_queue.Execute(list));
    }

    public void Dispose()
    {
        _commandList.Dispose();
        _allocator.Dispose();
        _upload?.Dispose();
        _readback?.Dispose();
        _queue.Dispose();
    }

    private struct Plane
    {
        public D3D12_PLACED_SUBRESOURCE_FOOTPRINT Footprint;
        public int Rows;
        public int RowBytes;
    }
}
