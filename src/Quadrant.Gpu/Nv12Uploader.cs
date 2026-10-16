namespace Quadrant.Gpu;

/// <summary>Copies CPU NV12 images into GPU textures through a copy queue. Setup-time use only; each upload waits for completion.</summary>
public sealed unsafe class Nv12Uploader : IDisposable
{
    private readonly ID3D12Device _device;
    private readonly D3D12Queue _queue;
    private readonly IComObject<ID3D12CommandAllocator> _allocator;
    private readonly IComObject<ID3D12GraphicsCommandList> _commandList;
    private readonly IComObject<ID3D12Resource> _staging;
    private readonly D3D12_PLACED_SUBRESOURCE_FOOTPRINT _yFootprint;
    private readonly D3D12_PLACED_SUBRESOURCE_FOOTPRINT _uvFootprint;
    private readonly ulong _stagingSize;

    public Nv12Uploader(ID3D12Device device, uint width, uint height)
    {
        _device = device;
        Width = width;
        Height = height;
        _queue = new D3D12Queue(device, D3D12_COMMAND_LIST_TYPE.D3D12_COMMAND_LIST_TYPE_COPY, D3D12_COMMAND_QUEUE_PRIORITY.D3D12_COMMAND_QUEUE_PRIORITY_NORMAL);

        var desc = new D3D12_RESOURCE_DESC
        {
            Dimension = D3D12_RESOURCE_DIMENSION.D3D12_RESOURCE_DIMENSION_TEXTURE2D,
            Width = width,
            Height = height,
            DepthOrArraySize = 1,
            MipLevels = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_NV12,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
        };

        var footprints = stackalloc D3D12_PLACED_SUBRESOURCE_FOOTPRINT[2];
        ulong totalBytes;
        device.GetCopyableFootprints(desc, 0, 2, 0, (nint)footprints, 0, 0, (nint)(&totalBytes));
        _yFootprint = footprints[0];
        _uvFootprint = footprints[1];

        _stagingSize = totalBytes;
        _staging = D3D12Resources.CreateBuffer(device, totalBytes, D3D12_HEAP_TYPE.D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_GENERIC_READ);

        device.CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE.D3D12_COMMAND_LIST_TYPE_COPY, typeof(ID3D12CommandAllocator).GUID, out var allocatorPtr).ThrowOnError();
        _allocator = ComInterop.Wrap<ID3D12CommandAllocator>(allocatorPtr);
        device.CreateCommandList(0, D3D12_COMMAND_LIST_TYPE.D3D12_COMMAND_LIST_TYPE_COPY, _allocator.Object, null, typeof(ID3D12GraphicsCommandList).GUID, out var listPtr).ThrowOnError();
        _commandList = ComInterop.Wrap<ID3D12GraphicsCommandList>(listPtr);
        _commandList.Object.Close().ThrowOnError();
    }

    public uint Width { get; }

    public uint Height { get; }

    /// <summary>Creates a texture suitable as video encode input and fills it with the given planes (tightly packed rows).</summary>
    public IComObject<ID3D12Resource> CreateTexture(ReadOnlySpan<byte> luma, ReadOnlySpan<byte> chroma)
    {
        var texture = D3D12Resources.CreateTexture2D(_device, Width, Height, DXGI_FORMAT.DXGI_FORMAT_NV12);
        Upload(texture.Object, luma, chroma);
        return texture;
    }

    public void Upload(ID3D12Resource texture, ReadOnlySpan<byte> luma, ReadOnlySpan<byte> chroma)
    {
        var mapped = (byte*)D3D12Resources.Map(_staging.Object, 0);
        CopyPlane(luma, (int)Width, (int)Height, mapped + _yFootprint.Offset, (int)_yFootprint.Footprint.RowPitch);
        CopyPlane(chroma, (int)Width, (int)Height / 2, mapped + _uvFootprint.Offset, (int)_uvFootprint.Footprint.RowPitch);
        D3D12Resources.Unmap(_staging.Object, _stagingSize);

        _allocator.Object.Reset().ThrowOnError();
        var list = _commandList.Object;
        list.Reset(_allocator.Object, null).ThrowOnError();

        var texturePtr = ComObject.ToComInstanceOfTypeNoAddRef<ID3D12Resource>(texture);
        var stagingPtr = _staging.ToComInstanceNoAddRef();
        CopyPlaneRegion(list, texturePtr, 0, stagingPtr, _yFootprint);
        CopyPlaneRegion(list, texturePtr, 1, stagingPtr, _uvFootprint);
        list.Close().ThrowOnError();

        _queue.Wait(_queue.Execute(list));
    }

    private static void CopyPlane(ReadOnlySpan<byte> source, int rowBytes, int rows, byte* destination, int pitch)
    {
        for (var row = 0; row < rows; row++)
            source.Slice(row * rowBytes, rowBytes).CopyTo(new Span<byte>(destination + ((long)row * pitch), rowBytes));
    }

    private static void CopyPlaneRegion(ID3D12GraphicsCommandList list, nint texture, uint plane, nint staging, in D3D12_PLACED_SUBRESOURCE_FOOTPRINT footprint)
    {
        var destination = new D3D12_TEXTURE_COPY_LOCATION { pResource = texture, Type = D3D12_TEXTURE_COPY_TYPE.D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX };
        destination.Anonymous.SubresourceIndex = plane;
        var source = new D3D12_TEXTURE_COPY_LOCATION { pResource = staging, Type = D3D12_TEXTURE_COPY_TYPE.D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT };
        source.Anonymous.PlacedFootprint = footprint;
        list.CopyTextureRegion(destination, 0, 0, 0, source, 0);
    }

    public void Dispose()
    {
        _commandList.Dispose();
        _allocator.Dispose();
        _staging.Dispose();
        _queue.Dispose();
    }
}
