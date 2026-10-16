using System.Runtime.CompilerServices;

namespace Quadrant.Gpu;

/// <summary>
/// Allocation-free D3D12 calls for per-frame code, made through vtable slots on raw interface pointers. The generated
/// DirectNAot wrappers marshal interface and array arguments on every call; these do not. Callers keep the objects alive
/// and pass pointers of the named interface (see <see cref="ComInterop.InterfacePointer{T}"/>).
/// Slot numbers follow d3d12.h and d3d12video.h: IUnknown is 0-2, ID3D12Object 3-6, ID3D12DeviceChild 7.
/// </summary>
[SkipLocalsInit]
public static unsafe class D3D12Vtable
{
    private static void* Slot(nint obj, int index) => (*(void***)obj)[index];

    /// <summary>ID3D12CommandAllocator::Reset.</summary>
    public static HRESULT ResetAllocator(nint allocator) =>
        ((delegate* unmanaged[Stdcall]<nint, int>)Slot(allocator, 8))(allocator);

    /// <summary>ID3D12VideoEncodeCommandList::Close.</summary>
    public static HRESULT CloseVideoEncodeList(nint list) =>
        ((delegate* unmanaged[Stdcall]<nint, int>)Slot(list, 9))(list);

    /// <summary>ID3D12VideoEncodeCommandList::Reset.</summary>
    public static HRESULT ResetVideoEncodeList(nint list, nint allocator) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, int>)Slot(list, 10))(list, allocator);

    /// <summary>ID3D12VideoEncodeCommandList::ResourceBarrier.</summary>
    public static void VideoEncodeResourceBarrier(nint list, uint count, D3D12_RESOURCE_BARRIER* barriers) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, D3D12_RESOURCE_BARRIER*, void>)Slot(list, 12))(list, count, barriers);

    /// <summary>ID3D12VideoEncodeCommandList2::EncodeFrame.</summary>
    public static void EncodeFrame(
        nint list,
        nint encoder,
        nint heap,
        D3D12_VIDEO_ENCODER_ENCODEFRAME_INPUT_ARGUMENTS* input,
        D3D12_VIDEO_ENCODER_ENCODEFRAME_OUTPUT_ARGUMENTS* output) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, D3D12_VIDEO_ENCODER_ENCODEFRAME_INPUT_ARGUMENTS*, D3D12_VIDEO_ENCODER_ENCODEFRAME_OUTPUT_ARGUMENTS*, void>)Slot(list, 27))(
            list, encoder, heap, input, output);

    /// <summary>ID3D12VideoEncodeCommandList2::ResolveEncoderOutputMetadata.</summary>
    public static void ResolveEncoderOutputMetadata(
        nint list,
        D3D12_VIDEO_ENCODER_RESOLVE_METADATA_INPUT_ARGUMENTS* input,
        D3D12_VIDEO_ENCODER_RESOLVE_METADATA_OUTPUT_ARGUMENTS* output) =>
        ((delegate* unmanaged[Stdcall]<nint, D3D12_VIDEO_ENCODER_RESOLVE_METADATA_INPUT_ARGUMENTS*, D3D12_VIDEO_ENCODER_RESOLVE_METADATA_OUTPUT_ARGUMENTS*, void>)Slot(list, 28))(
            list, input, output);

    /// <summary>ID3D12CommandQueue::ExecuteCommandLists.</summary>
    public static void ExecuteCommandLists(nint queue, uint count, nint* lists) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, nint*, void>)Slot(queue, 10))(queue, count, lists);

    /// <summary>ID3D12CommandQueue::Signal.</summary>
    public static HRESULT Signal(nint queue, nint fence, ulong value) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, ulong, int>)Slot(queue, 14))(queue, fence, value);

    /// <summary>ID3D12Fence::GetCompletedValue.</summary>
    public static ulong GetCompletedValue(nint fence) =>
        ((delegate* unmanaged[Stdcall]<nint, ulong>)Slot(fence, 8))(fence);

    /// <summary>ID3D12Fence::SetEventOnCompletion.</summary>
    public static HRESULT SetEventOnCompletion(nint fence, ulong value, nint eventHandle) =>
        ((delegate* unmanaged[Stdcall]<nint, ulong, nint, int>)Slot(fence, 9))(fence, value, eventHandle);

    /// <summary>ID3D12Resource::Map.</summary>
    public static HRESULT Map(nint resource, uint subresource, D3D12_RANGE* readRange, void** data) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, D3D12_RANGE*, void**, int>)Slot(resource, 8))(resource, subresource, readRange, data);

    /// <summary>ID3D12Resource::Unmap.</summary>
    public static void Unmap(nint resource, uint subresource, D3D12_RANGE* writtenRange) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, D3D12_RANGE*, void>)Slot(resource, 9))(resource, subresource, writtenRange);
}
