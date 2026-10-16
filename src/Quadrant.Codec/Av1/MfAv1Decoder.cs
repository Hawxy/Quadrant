using System.Runtime.InteropServices;

namespace Quadrant.Codec.Av1;

/// <summary>A decoded picture: one subresource of a texture in the decoder's pool, valid until the decoder produces the next.</summary>
/// <param name="Texture">An ID3D11Texture2D pointer the decoder owns; do not release it.</param>
/// <param name="Time">The time passed with the temporal unit that produced the picture.</param>
public readonly record struct DecodedPicture(nint Texture, uint Subresource, long Time);

/// <summary>
/// AV1 decoding through the hardware-accelerated Media Foundation decoder (the AV1 Video Extension), on a D3D11
/// device. Pictures stay on the GPU as NV12 textures from the decoder's pool. Low-latency mode, so each temporal unit
/// comes out as soon as it is decoded. Per-frame calls go through vtable slots and do not allocate. Single-threaded.
/// </summary>
public sealed unsafe class MfAv1Decoder : IDisposable
{
    private const int InputSamples = 4;
    private static readonly Guid DxgiBufferIid = typeof(IMFDXGIBuffer).GUID;
    private static readonly Guid Texture2DIid = typeof(ID3D11Texture2D).GUID;

    private readonly IComObject<IMFTransform> _transform;
    private readonly nint _transformPointer;
    private readonly IComObject<IMFDXGIDeviceManager> _deviceManager;
    private readonly InputSlot[] _inputs = new InputSlot[InputSamples];
    private int _nextSample;
    private nint _held;

    public MfAv1Decoder(ID3D11Device device, uint width, uint height)
    {
        MediaFoundation.Startup();
        using var activate = SelectTransform(out var name);
        Name = name;
        try
        {
            activate.Object.ActivateObject(typeof(IMFTransform).GUID, out var transformPtr).ThrowOnError();
            _transform = ComInterop.Wrap<IMFTransform>(transformPtr);
            _transformPointer = ComInterop.InterfacePointer(_transform);
            var transform = _transform.Object;

            transform.GetAttributes(out var attributes).ThrowOnError();
            using (var transformAttributes = new ComObject<IMFAttributes>(attributes))
            {
                if (transformAttributes.Object.GetUINT32(Constants.MF_TRANSFORM_ASYNC, out var isAsync).IsSuccess && isAsync != 0)
                    throw new NotSupportedException($"{name} is an asynchronous transform; only synchronous decoders are supported.");

                if (transformAttributes.Object.GetUINT32(Constants.MF_SA_D3D11_AWARE, out var aware).IsError || aware == 0)
                    throw new NotSupportedException($"{name} cannot decode into D3D11 textures.");

                transformAttributes.Object.SetUINT32(Constants.MF_LOW_LATENCY, 1).ThrowOnError();
            }

            if (transform is ICodecAPI codecApi)
                codecApi.SetValue(Constants.CODECAPI_AVLowLatencyMode, BoolVariant(true));

            Functions.MFCreateDXGIDeviceManager(out var resetToken, out var manager).ThrowOnError();
            _deviceManager = new ComObject<IMFDXGIDeviceManager>(manager);
            _deviceManager.Object.ResetDevice(ComObject.ToComInstanceOfTypeNoAddRef<ID3D11Device>(device), resetToken).ThrowOnError();
            transform.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_SET_D3D_MANAGER, (nuint)_deviceManager.ToComInstanceNoAddRef()).ThrowOnError();

            SetInputType(transform, width, height);
            SelectNv12Output(transform);

            transform.GetOutputStreamInfo(0, out var streamInfo).ThrowOnError();
            if ((streamInfo.dwFlags & (uint)_MFT_OUTPUT_STREAM_INFO_FLAGS.MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) == 0)
                throw new NotSupportedException($"{name} does not provide its own output samples in D3D11 mode.");

            for (var i = 0; i < InputSamples; i++)
            {
                Functions.MFCreateSample(out var sample).ThrowOnError();
                _inputs[i] = new InputSlot(new ComObject<IMFSample>(sample));
            }

            transform.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0).ThrowOnError();
            transform.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0).ThrowOnError();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string Name { get; }

    /// <summary>True when an AV1 decoder that writes D3D11 textures is registered (the AV1 Video Extension is installed).</summary>
    public static bool IsAvailable()
    {
        MediaFoundation.Startup();
        try
        {
            using var activate = SelectTransform(out _);
            return true;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Decodes one temporal unit. Returns true with the newest picture it produced. The newest picture stays valid
    /// (see <see cref="TryGetPicture"/>) until a later one replaces it, a flush or disposal.
    /// </summary>
    public bool Decode(ReadOnlySpan<byte> temporalUnit, long time, out DecodedPicture picture)
    {
        var input = _inputs[_nextSample];
        _nextSample = (_nextSample + 1) % InputSamples;
        input.Fill(temporalUnit, time);

        var produced = false;
        var hr = MediaFoundation.ProcessInput(_transformPointer, 0, input.Pointer, 0);
        if (hr.UValue == MediaFoundation.NotAccepting)
        {
            // The decoder holds a picture we have not collected; take it, then retry.
            produced = Drain();
            hr = MediaFoundation.ProcessInput(_transformPointer, 0, input.Pointer, 0);
        }

        hr.ThrowOnError();
        produced |= Drain();
        picture = default;
        return produced && TryGetPicture(out picture);
    }

    /// <summary>The newest picture decoded, if there is one.</summary>
    public bool TryGetPicture(out DecodedPicture picture)
    {
        picture = default;
        if (_held == 0)
            return false;

        nint buffer;
        MediaFoundation.GetBufferByIndex(_held, 0, &buffer).ThrowOnError();
        try
        {
            ComInterop.QueryInterface(buffer, DxgiBufferIid, out var dxgiBuffer).ThrowOnError();
            try
            {
                var iid = Texture2DIid;
                nint texture;
                uint subresource;
                long time;
                MediaFoundation.GetResource(dxgiBuffer, &iid, &texture).ThrowOnError();
                MediaFoundation.GetSubresourceIndex(dxgiBuffer, &subresource).ThrowOnError();
                MediaFoundation.GetSampleTime(_held, &time).ThrowOnError();

                // The held sample keeps the texture alive.
                ComInterop.Release(texture);
                picture = new DecodedPicture(texture, subresource, time);
                return true;
            }
            finally
            {
                ComInterop.Release(dxgiBuffer);
            }
        }
        finally
        {
            ComInterop.Release(buffer);
        }
    }

    /// <summary>Discards queued input and output, as after a stream restart.</summary>
    public void Flush()
    {
        ReleaseHeld();
        _transform.Object.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_COMMAND_FLUSH, 0).ThrowOnError();
    }

    /// <summary>Collects every picture the decoder has ready, keeping the newest; true when there was one.</summary>
    private bool Drain()
    {
        var produced = false;
        while (true)
        {
            var output = default(MFT_OUTPUT_DATA_BUFFER);
            uint status;
            var hr = MediaFoundation.ProcessOutput(_transformPointer, 0, 1, &output, &status);
            if (output.pEvents != 0)
                Marshal.Release(output.pEvents);

            if (hr.UValue == MediaFoundation.TransformNeedMoreInput)
                return produced;

            if (hr.UValue == MediaFoundation.TransformStreamChange)
            {
                SelectNv12Output(_transform.Object);
                continue;
            }

            hr.ThrowOnError();
            if (output.pSample != 0)
            {
                ReleaseHeld();
                _held = output.pSample;
                produced = true;
            }
        }
    }

    private void ReleaseHeld()
    {
        if (_held != 0)
        {
            ComInterop.Release(_held);
            _held = 0;
        }
    }

    private static void SetInputType(IMFTransform transform, uint width, uint height)
    {
        Functions.MFCreateMediaType(out var input).ThrowOnError();
        using var inputType = new ComObject<IMFMediaType>(input);
        var t = inputType.Object;
        t.SetGUID(Constants.MF_MT_MAJOR_TYPE, Constants.MFMediaType_Video).ThrowOnError();
        t.SetGUID(Constants.MF_MT_SUBTYPE, Constants.MFVideoFormat_AV1).ThrowOnError();
        t.SetUINT64(Constants.MF_MT_FRAME_SIZE, ((ulong)width << 32) | height).ThrowOnError();
        t.SetUINT32(Constants.MF_MT_INTERLACE_MODE, (uint)MFVideoInterlaceMode.MFVideoInterlace_Progressive).ThrowOnError();
        transform.SetInputType(0, t, 0).ThrowOnError();
    }

    private static void SelectNv12Output(IMFTransform transform)
    {
        for (uint i = 0; transform.GetOutputAvailableType(0, i, out var available).IsSuccess; i++)
        {
            using var type = new ComObject<IMFMediaType>(available);
            if (type.Object.GetGUID(Constants.MF_MT_SUBTYPE, out var subtype).IsSuccess && subtype == Constants.MFVideoFormat_NV12)
            {
                transform.SetOutputType(0, type.Object, 0).ThrowOnError();
                return;
            }
        }

        throw new NotSupportedException("The AV1 decoder offers no NV12 output.");
    }

    private static IComObject<IMFActivate> SelectTransform(out string name)
    {
        var input = new MFT_REGISTER_TYPE_INFO { guidMajorType = Constants.MFMediaType_Video, guidSubtype = Constants.MFVideoFormat_AV1 };
        var output = new MFT_REGISTER_TYPE_INFO { guidMajorType = Constants.MFMediaType_Video, guidSubtype = Constants.MFVideoFormat_NV12 };
        const uint flags = (uint)(MFT_ENUM_FLAG.MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG.MFT_ENUM_FLAG_LOCALMFT | MFT_ENUM_FLAG.MFT_ENUM_FLAG_SORTANDFILTER);
        Functions.MFTEnumEx(Constants.MFT_CATEGORY_VIDEO_DECODER, flags, (nint)(&input), (nint)(&output), out var array, out var count).ThrowOnError();

        IComObject<IMFActivate>? selected = null;
        name = "";
        try
        {
            for (var i = 0; i < count; i++)
            {
                var activate = ComInterop.Wrap<IMFActivate>(Marshal.ReadIntPtr(array, i * IntPtr.Size));
                if (selected is not null)
                {
                    activate.Dispose();
                    continue;
                }

                selected = activate;
                if (activate.Object.GetAllocatedString(Constants.MFT_FRIENDLY_NAME_Attribute, out var friendly, out _).IsSuccess)
                    name = friendly.ToStringAndDispose() ?? "";
            }
        }
        finally
        {
            Marshal.FreeCoTaskMem(array);
        }

        return selected ?? throw new NotSupportedException("No AV1 decoder is registered with Media Foundation; install the AV1 Video Extension from the Microsoft Store.");
    }

    private static VARIANT BoolVariant(bool value)
    {
        var variant = default(VARIANT);
        variant.Anonymous.Anonymous.vt = VARENUM.VT_BOOL;
        variant.Anonymous.Anonymous.Anonymous.boolVal = new VARIANT_BOOL(value ? (short)-1 : (short)0);
        return variant;
    }

    /// <summary>An input sample and the memory buffer it owns, grown to fit the largest temporal unit so far.</summary>
    private sealed class InputSlot(IComObject<IMFSample> sample) : IDisposable
    {
        private IComObject<IMFMediaBuffer>? _buffer;
        private uint _capacity;

        public nint Pointer { get; } = ComInterop.InterfacePointer(sample);

        public void Fill(ReadOnlySpan<byte> temporalUnit, long time)
        {
            if (_buffer is null || _capacity < temporalUnit.Length)
            {
                var capacity = Math.Max(64u * 1024, BitOperations.RoundUpToPowerOf2((uint)temporalUnit.Length));
                sample.Object.RemoveAllBuffers().ThrowOnError();
                _buffer?.Dispose();
                Functions.MFCreateMemoryBuffer(capacity, out var created).ThrowOnError();
                _buffer = new ComObject<IMFMediaBuffer>(created);
                _capacity = capacity;
                sample.Object.AddBuffer(_buffer.Object).ThrowOnError();
            }

            var buffer = _buffer.Object;
            buffer.Lock(out var data, 0, 0).ThrowOnError();
            temporalUnit.CopyTo(new Span<byte>((void*)data, temporalUnit.Length));
            buffer.Unlock().ThrowOnError();
            buffer.SetCurrentLength((uint)temporalUnit.Length).ThrowOnError();
            sample.Object.SetSampleTime(time).ThrowOnError();
        }

        public void Dispose()
        {
            _buffer?.Dispose();
            sample.Dispose();
        }
    }

    public void Dispose()
    {
        ReleaseHeld();
        if (_transform is not null)
        {
            _transform.Object.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
            _transform.Object.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_COMMAND_FLUSH, 0);
            _transform.Object.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_SET_D3D_MANAGER, 0);
        }

        foreach (var input in _inputs)
            input?.Dispose();

        _transform?.Dispose();
        _deviceManager?.Dispose();
    }
}
