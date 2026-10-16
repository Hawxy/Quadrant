using System.Runtime.CompilerServices;

namespace Quadrant.Codec.Av1;

/// <summary>
/// Media Foundation startup, plus allocation-free calls for per-frame code through vtable slots on raw interface
/// pointers. The generated wrappers allocate a managed object for every interface a method returns; these do not.
/// Slot numbers follow mftransform.h and mfobjects.h: IUnknown is 0-2 and IMFAttributes 3-32.
/// </summary>
[SkipLocalsInit]
internal static unsafe class MediaFoundation
{
    public const uint TransformNeedMoreInput = 0xC00D6D72;
    public const uint TransformStreamChange = 0xC00D6D61;
    public const uint NotAccepting = 0xC00D36B5;

    private static readonly Lazy<HRESULT> StartupResult = new(() => Functions.MFStartup(Constants.MF_VERSION, Constants.MFSTARTUP_FULL));

    public static void Startup() => StartupResult.Value.ThrowOnError();

    private static void* Slot(nint obj, int index) => (*(void***)obj)[index];

    /// <summary>IMFTransform::ProcessInput.</summary>
    public static HRESULT ProcessInput(nint transform, uint stream, nint sample, uint flags) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)Slot(transform, 24))(transform, stream, sample, flags);

    /// <summary>IMFTransform::ProcessOutput.</summary>
    public static HRESULT ProcessOutput(nint transform, uint flags, uint count, MFT_OUTPUT_DATA_BUFFER* buffers, uint* status) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, MFT_OUTPUT_DATA_BUFFER*, uint*, int>)Slot(transform, 25))(transform, flags, count, buffers, status);

    /// <summary>IMFSample::GetSampleTime.</summary>
    public static HRESULT GetSampleTime(nint sample, long* time) =>
        ((delegate* unmanaged[Stdcall]<nint, long*, int>)Slot(sample, 35))(sample, time);

    /// <summary>IMFSample::GetBufferByIndex.</summary>
    public static HRESULT GetBufferByIndex(nint sample, uint index, nint* buffer) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(sample, 40))(sample, index, buffer);

    /// <summary>IMFDXGIBuffer::GetResource.</summary>
    public static HRESULT GetResource(nint dxgiBuffer, Guid* iid, nint* resource) =>
        ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(dxgiBuffer, 3))(dxgiBuffer, iid, resource);

    /// <summary>IMFDXGIBuffer::GetSubresourceIndex.</summary>
    public static HRESULT GetSubresourceIndex(nint dxgiBuffer, uint* index) =>
        ((delegate* unmanaged[Stdcall]<nint, uint*, int>)Slot(dxgiBuffer, 4))(dxgiBuffer, index);
}
