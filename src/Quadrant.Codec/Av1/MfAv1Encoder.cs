using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Quadrant.Codec.Av1;

/// <summary>A hardware AV1 encoder transform registered with Media Foundation.</summary>
/// <param name="HardwareVendorId">Vendor id string such as "VEN_10DE", empty when the transform does not report one.</param>
public readonly record struct MfEncoderInfo(string Name, string HardwareVendorId);

/// <summary>
/// AV1 encoding through the vendor's hardware Media Foundation transform, fed with D3D11 NV12 textures.
/// The transform writes the complete bitstream, so there are no CPU headers or reference management here; in exchange,
/// only the controls the vendor exposes through ICodecAPI are available. One frame in flight, low-latency mode, CBR.
/// Loss recovery can use a key frame, long-term references (LTR) or gradual intra refresh, if the vendor supports them.
/// </summary>
public sealed unsafe class MfAv1Encoder : IDisposable
{
    private const uint METransformNeedInput = 601;
    private const uint METransformHaveOutput = 602;
    private const uint MfETransformStreamChange = 0xC00D6D61;
    private const long HundredNanosecondsPerSecond = 10_000_000;

    private static readonly Lazy<HRESULT> Startup = new(() => Functions.MFStartup(Constants.MF_VERSION, Constants.MFSTARTUP_FULL));

    private static readonly (string Name, Guid Api)[] ProbedControls =
    [
        ("LowLatencyMode", Constants.CODECAPI_AVLowLatencyMode),
        ("RateControlMode", Constants.CODECAPI_AVEncCommonRateControlMode),
        ("MeanBitRate", Constants.CODECAPI_AVEncCommonMeanBitRate),
        ("BufferSize", Constants.CODECAPI_AVEncCommonBufferSize),
        ("MaxBitRate", Constants.CODECAPI_AVEncCommonMaxBitRate),
        ("GOPSize", Constants.CODECAPI_AVEncMPVGOPSize),
        ("ForceKeyFrame", Constants.CODECAPI_AVEncVideoForceKeyFrame),
        ("LTRBufferControl", Constants.CODECAPI_AVEncVideoLTRBufferControl),
        ("MarkLTRFrame", Constants.CODECAPI_AVEncVideoMarkLTRFrame),
        ("UseLTRFrame", Constants.CODECAPI_AVEncVideoUseLTRFrame),
        ("GradualIntraRefresh", Constants.CODECAPI_AVEncVideoGradualIntraRefresh),
        ("MaxNumRefFrame", Constants.CODECAPI_AVEncVideoMaxNumRefFrame),
        ("TemporalLayerCount", Constants.CODECAPI_AVEncVideoTemporalLayerCount),
        ("QualityVsSpeed", Constants.CODECAPI_AVEncCommonQualityVsSpeed),
        ("MinQP", Constants.CODECAPI_AVEncVideoMinQP),
        ("MaxQP", Constants.CODECAPI_AVEncVideoMaxQP),
        ("SliceControlMode", Constants.CODECAPI_AVEncSliceControlMode),
    ];

    private readonly Av1EncoderOptions _options;
    private readonly IComObject<IMFActivate> _activate;
    private readonly IComObject<IMFTransform> _transform;
    private readonly IMFMediaEventGenerator _events;
    private readonly ICodecAPI? _codecApi;
    private readonly IComObject<IMFDXGIDeviceManager> _deviceManager;
    private readonly MFT_OUTPUT_DATA_BUFFER[] _outputBuffers = new MFT_OUTPUT_DATA_BUFFER[1];
    private readonly IComObject<IMFSample>? _ownedOutputSample;
    private readonly byte[] _output;
    private readonly long _frameDuration;
    private readonly List<string> _rejectedSettings = [];

    private readonly List<string> _unmatchedOutputs = [];
    private readonly long[] _ltrFrames;
    private readonly List<string> _ltrEvents = [];

    private int _outputLength;
    private int _inputRequests;
    private long _frameNumber;
    private int _nextLtrSlot;
    private int _pendingUseLtrSlot = -1;
    private uint _pendingIntraRefresh;

    public MfAv1Encoder(ID3D11Device device, Av1EncoderOptions options, uint vendorId)
    {
        Startup.Value.ThrowOnError();
        _options = options;
        _frameDuration = HundredNanosecondsPerSecond * options.FrameRateDenominator / options.FrameRateNumerator;
        _ltrFrames = new long[options.LtrFrames];
        Array.Fill(_ltrFrames, -1L);

        _activate = SelectTransform(vendorId, out var name);
        Name = name;
        try
        {
            _activate.Object.ActivateObject(typeof(IMFTransform).GUID, out var transformPtr).ThrowOnError();
            _transform = ComInterop.Wrap<IMFTransform>(transformPtr);
            var transform = _transform.Object;

            _transform.Object.GetAttributes(out var attributes).ThrowOnError();
            using (var transformAttributes = new ComObject<IMFAttributes>(attributes))
            {
                if (transformAttributes.Object.GetUINT32(Constants.MF_TRANSFORM_ASYNC, out var isAsync).IsError || isAsync == 0)
                    throw new NotSupportedException($"{name} is a synchronous transform; only asynchronous hardware encoders are supported.");

                transformAttributes.Object.SetUINT32(Constants.MF_TRANSFORM_ASYNC_UNLOCK, 1).ThrowOnError();
                transformAttributes.Object.SetUINT32(Constants.MF_LOW_LATENCY, 1);
            }

            _events = (IMFMediaEventGenerator)transform;
            _codecApi = transform as ICodecAPI;

            Functions.MFCreateDXGIDeviceManager(out var resetToken, out var manager).ThrowOnError();
            _deviceManager = new ComObject<IMFDXGIDeviceManager>(manager);
            _deviceManager.Object.ResetDevice(ComObject.ToComInstanceOfTypeNoAddRef<ID3D11Device>(device), resetToken).ThrowOnError();
            transform.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_SET_D3D_MANAGER, (nuint)_deviceManager.ToComInstanceNoAddRef()).ThrowOnError();

            // Some transforms only read rate control and GOP settings while negotiating media types.
            ConfigureCodec(options);
            SetMediaTypes(transform, options);
            SupportedControls = ProbeControls();

            transform.GetOutputStreamInfo(0, out var streamInfo).ThrowOnError();
            const uint providesSamples = (uint)(_MFT_OUTPUT_STREAM_INFO_FLAGS.MFT_OUTPUT_STREAM_PROVIDES_SAMPLES | _MFT_OUTPUT_STREAM_INFO_FLAGS.MFT_OUTPUT_STREAM_CAN_PROVIDE_SAMPLES);
            if ((streamInfo.dwFlags & providesSamples) == 0)
                _ownedOutputSample = CreateOutputSample(Math.Max(streamInfo.cbSize, options.Width * options.Height * 3 / 2));

            _output = new byte[(options.Width * options.Height * 3 / 2) + 65536];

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

    /// <summary>ICodecAPI controls the transform reports as supported.</summary>
    public IReadOnlyList<string> SupportedControls { get; } = [];

    /// <summary>Settings the transform rejected while configuring CBR low-latency encoding.</summary>
    public IReadOnlyList<string> RejectedSettings => _rejectedSettings;

    /// <summary>Outputs whose timestamp did not match the frame being waited for (frame, timestamp, bytes); they are discarded.</summary>
    public IReadOnlyList<string> UnmatchedOutputs => _unmatchedOutputs;

    /// <summary>LTR marks and uses as requested and as reported by MFSampleExtension_LongTermReferenceFrameInfo.</summary>
    public IReadOnlyList<string> LtrEvents => _ltrEvents;

    /// <summary>
    /// Makes the next frame predict only from the newest LTR frame at or before <paramref name="lastGoodFrame"/>.
    /// Returns false when no such LTR frame exists; recover with a key frame instead.
    /// </summary>
    public bool RecoverFromLtr(long lastGoodFrame)
    {
        var best = -1;
        for (var slot = 0; slot < _ltrFrames.Length; slot++)
        {
            if (_ltrFrames[slot] >= 0 && _ltrFrames[slot] <= lastGoodFrame && (best < 0 || _ltrFrames[slot] > _ltrFrames[best]))
                best = slot;
        }

        _pendingUseLtrSlot = best;
        return best >= 0;
    }

    /// <summary>Starts a gradual intra refresh wave over <paramref name="frames"/> frames from the next frame.</summary>
    public void RequestIntraRefresh(uint frames) => _pendingIntraRefresh = frames;

    /// <summary>The temporal unit produced by the last <see cref="Encode"/> call.</summary>
    public ReadOnlySpan<byte> EncodedData => _output.AsSpan(0, _outputLength);

    /// <summary>Lists hardware AV1 encoder transforms that accept NV12.</summary>
    public static List<MfEncoderInfo> EnumerateHardwareEncoders()
    {
        Startup.Value.ThrowOnError();
        var result = new List<MfEncoderInfo>();
        foreach (var activate in EnumerateActivates())
        {
            using (activate)
                result.Add(new MfEncoderInfo(ReadString(activate.Object, Constants.MFT_FRIENDLY_NAME_Attribute), ReadString(activate.Object, Constants.MFT_ENUM_HARDWARE_VENDOR_ID_Attribute)));
        }

        return result;
    }

    /// <summary>Encodes a D3D11 NV12 texture and waits for the compressed frame.</summary>
    public Av1EncodedFrame Encode(ID3D11Texture2D input, bool forceKeyFrame = false)
    {
        var expectedTime = _frameNumber * _frameDuration;
        while (_inputRequests == 0)
        {
            var type = NextEvent();
            if (type == METransformNeedInput)
                _inputRequests++;
            else if (type == METransformHaveOutput)
                RecordUnmatched(CollectOutput(out _, out var time, out _, out _), time);
        }

        if (forceKeyFrame && _frameNumber > 0)
            TrySet(Constants.CODECAPI_AVEncVideoForceKeyFrame, UInt32Variant(1), "ForceKeyFrame");

        if (forceKeyFrame)
            Array.Fill(_ltrFrames, -1L);

        if (_pendingIntraRefresh > 0)
        {
            TrySet(Constants.CODECAPI_AVEncVideoGradualIntraRefresh, UInt32Variant(_pendingIntraRefresh), "GradualIntraRefresh");
            _pendingIntraRefresh = 0;
        }

        if (_pendingUseLtrSlot >= 0)
        {
            // Bits 0-15: slots this frame may reference; bit 16: later frames may not use older short-term references.
            TrySet(Constants.CODECAPI_AVEncVideoUseLTRFrame, UInt32Variant((1u << 16) | (1u << _pendingUseLtrSlot)), "UseLTRFrame");
            LogLtr($"frame {_frameNumber}: use LTR slot {_pendingUseLtrSlot} (frame {_ltrFrames[_pendingUseLtrSlot]})");
            _pendingUseLtrSlot = -1;
        }

        var markedSlot = -1;
        if (_ltrFrames.Length > 0 && _frameNumber % _options.LtrMarkInterval == 0)
        {
            markedSlot = _nextLtrSlot;
            _nextLtrSlot = (_nextLtrSlot + 1) % _ltrFrames.Length;
            TrySet(Constants.CODECAPI_AVEncVideoMarkLTRFrame, UInt32Variant((uint)markedSlot), "MarkLTRFrame");
        }

        Functions.MFCreateDXGISurfaceBuffer(typeof(ID3D11Texture2D).GUID, ComObject.ToComInstanceOfTypeNoAddRef<ID3D11Texture2D>(input), 0, false, out var buffer).ThrowOnError();
        Functions.MFCreateSample(out var sample).ThrowOnError();
        using (var inputBuffer = new ComObject<IMFMediaBuffer>(buffer))
        using (var inputSample = new ComObject<IMFSample>(sample))
        {
            inputSample.Object.AddBuffer(inputBuffer.Object).ThrowOnError();
            inputSample.Object.SetSampleTime(expectedTime).ThrowOnError();
            inputSample.Object.SetSampleDuration(_frameDuration).ThrowOnError();

            var submitted = Stopwatch.GetTimestamp();
            _transform.Object.ProcessInput(0, inputSample.Object, 0).ThrowOnError();
            _inputRequests--;

            while (true)
            {
                var type = NextEvent();
                if (type == METransformNeedInput)
                {
                    _inputRequests++;
                    continue;
                }

                if (type != METransformHaveOutput)
                    continue;

                var completed = Stopwatch.GetTimestamp();
                var length = CollectOutput(out var isKeyFrame, out var outputTime, out var ltrInfo, out var qp);
                if (outputTime != expectedTime)
                {
                    RecordUnmatched(length, outputTime);
                    continue;
                }

                _outputLength = length;
                var collected = Stopwatch.GetTimestamp();
                if (markedSlot >= 0)
                {
                    _ltrFrames[markedSlot] = _frameNumber;
                    LogLtr($"frame {_frameNumber}: mark LTR slot {markedSlot}, encoder reports 0x{ltrInfo:X8}");
                }

                var frameNumber = _frameNumber++;
                return new Av1EncodedFrame(frameNumber, isKeyFrame ? -1 : frameNumber - 1, _outputLength, isKeyFrame, completed - submitted, collected - completed, qp, 1);
            }
        }
    }

    private void LogLtr(string message)
    {
        if (_ltrEvents.Count < 32)
            _ltrEvents.Add(message);
    }

    private void RecordUnmatched(int length, long time)
    {
        if (_unmatchedOutputs.Count < 16)
            _unmatchedOutputs.Add($"while frame {_frameNumber}: output for time {time} ({time / Math.Max(_frameDuration, 1)}), {length} bytes");
    }

    private int CollectOutput(out bool isKeyFrame, out long sampleTime, out uint ltrInfo, out ulong qp)
    {
        while (true)
        {
            _outputBuffers[0] = new MFT_OUTPUT_DATA_BUFFER
            {
                dwStreamID = 0,
                pSample = _ownedOutputSample is null ? 0 : _ownedOutputSample.ToComInstanceNoAddRef(),
            };

            var hr = _transform.Object.ProcessOutput(0, 1, _outputBuffers, out _);
            if (_outputBuffers[0].pEvents != 0)
                Marshal.Release(_outputBuffers[0].pEvents);

            if (hr.UValue == MfETransformStreamChange)
            {
                // The encoder renegotiated its output type (for example to add the sequence header); accept its choice.
                _transform.Object.GetOutputAvailableType(0, 0, out var available).ThrowOnError();
                using var availableType = new ComObject<IMFMediaType>(available);
                _transform.Object.SetOutputType(0, availableType.Object, 0).ThrowOnError();
                continue;
            }

            hr.ThrowOnError();
            break;
        }

        using var provided = _ownedOutputSample is null ? ComInterop.Wrap<IMFSample>(_outputBuffers[0].pSample) : null;
        var sample = (provided ?? _ownedOutputSample!).Object;
        isKeyFrame = sample.GetUINT32(Constants.MFSampleExtension_CleanPoint, out var cleanPoint).IsSuccess && cleanPoint != 0;
        sample.GetSampleTime(out sampleTime).ThrowOnError();
        if (sample.GetUINT32(Constants.MFSampleExtension_LongTermReferenceFrameInfo, out ltrInfo).IsError)
            ltrInfo = 0xFFFFFFFF;

        if (sample.GetUINT64(Constants.MFSampleExtension_VideoEncodeQP, out qp).IsError)
            qp = 0;

        sample.ConvertToContiguousBuffer(out var contiguous).ThrowOnError();
        using var buffer = new ComObject<IMFMediaBuffer>(contiguous);
        uint length;
        buffer.Object.Lock(out var data, 0, (nint)(&length)).ThrowOnError();
        try
        {
            new ReadOnlySpan<byte>((void*)data, (int)length).CopyTo(_output);
        }
        finally
        {
            buffer.Object.Unlock();
        }

        return (int)length;
    }

    private uint NextEvent()
    {
        _events.GetEvent(0, out var mediaEvent).ThrowOnError();
        using var wrapped = new ComObject<IMFMediaEvent>(mediaEvent);
        wrapped.Object.GetType(out var type).ThrowOnError();
        return type;
    }

    private static void SetMediaTypes(IMFTransform transform, Av1EncoderOptions options)
    {
        var frameSize = ((ulong)options.Width << 32) | options.Height;
        var frameRate = ((ulong)options.FrameRateNumerator << 32) | options.FrameRateDenominator;

        Functions.MFCreateMediaType(out var output).ThrowOnError();
        using (var outputType = new ComObject<IMFMediaType>(output))
        {
            var t = outputType.Object;
            t.SetGUID(Constants.MF_MT_MAJOR_TYPE, Constants.MFMediaType_Video).ThrowOnError();
            t.SetGUID(Constants.MF_MT_SUBTYPE, Constants.MFVideoFormat_AV1).ThrowOnError();
            t.SetUINT32(Constants.MF_MT_AVG_BITRATE, (uint)Math.Min(options.BitrateBps, uint.MaxValue)).ThrowOnError();
            t.SetUINT64(Constants.MF_MT_FRAME_SIZE, frameSize).ThrowOnError();
            t.SetUINT64(Constants.MF_MT_FRAME_RATE, frameRate).ThrowOnError();
            t.SetUINT64(Constants.MF_MT_PIXEL_ASPECT_RATIO, (1UL << 32) | 1).ThrowOnError();
            t.SetUINT32(Constants.MF_MT_INTERLACE_MODE, (uint)MFVideoInterlaceMode.MFVideoInterlace_Progressive).ThrowOnError();
            transform.SetOutputType(0, t, 0).ThrowOnError();
        }

        Functions.MFCreateMediaType(out var input).ThrowOnError();
        using (var inputType = new ComObject<IMFMediaType>(input))
        {
            var t = inputType.Object;
            t.SetGUID(Constants.MF_MT_MAJOR_TYPE, Constants.MFMediaType_Video).ThrowOnError();
            t.SetGUID(Constants.MF_MT_SUBTYPE, Constants.MFVideoFormat_NV12).ThrowOnError();
            t.SetUINT64(Constants.MF_MT_FRAME_SIZE, frameSize).ThrowOnError();
            t.SetUINT64(Constants.MF_MT_FRAME_RATE, frameRate).ThrowOnError();
            t.SetUINT64(Constants.MF_MT_PIXEL_ASPECT_RATIO, (1UL << 32) | 1).ThrowOnError();
            t.SetUINT32(Constants.MF_MT_INTERLACE_MODE, (uint)MFVideoInterlaceMode.MFVideoInterlace_Progressive).ThrowOnError();
            transform.SetInputType(0, t, 0).ThrowOnError();
        }
    }

    private void ConfigureCodec(Av1EncoderOptions options)
    {
        if (_codecApi is null)
        {
            _rejectedSettings.Add("ICodecAPI (not implemented)");
            return;
        }

        var frameBits = options.BitrateBps / options.FrameRate;
        TrySet(Constants.CODECAPI_AVLowLatencyMode, BoolVariant(true), "LowLatencyMode");
        TrySet(Constants.CODECAPI_AVEncCommonRateControlMode, UInt32Variant((uint)eAVEncCommonRateControlMode.eAVEncCommonRateControlMode_CBR), "RateControlMode=CBR");
        TrySet(Constants.CODECAPI_AVEncCommonMeanBitRate, UInt32Variant((uint)Math.Min(options.BitrateBps, uint.MaxValue)), "MeanBitRate");
        TrySet(Constants.CODECAPI_AVEncCommonBufferSize, UInt32Variant((uint)Math.Min(frameBits * options.VbvFrames, uint.MaxValue)), "BufferSize");

        // Trust mode 1 in bits 16-31: an LTR frame stays usable until the application stops naming it.
        if (options.LtrFrames > 0)
            TrySet(Constants.CODECAPI_AVEncVideoLTRBufferControl, UInt32Variant((1u << 16) | (uint)options.LtrFrames), "LTRBufferControl");

        if (options.IntraRefreshFrames > 0)
            TrySet(Constants.CODECAPI_AVEncVideoGradualIntraRefresh, UInt32Variant(options.IntraRefreshFrames), "GradualIntraRefresh");

        // A GOP longer than any session keeps key frames on demand only.
        TrySet(Constants.CODECAPI_AVEncMPVGOPSize, UInt32Variant(1_000_000), "GOPSize");
    }

    private List<string> ProbeControls()
    {
        var supported = new List<string>();
        if (_codecApi is null)
            return supported;

        foreach (var (name, api) in ProbedControls)
        {
            if (_codecApi.IsSupported(api).IsOk)
                supported.Add(name);
        }

        return supported;
    }

    private void TrySet(Guid api, VARIANT value, string name)
    {
        var hr = _codecApi?.SetValue(api, value) ?? new HRESULT(0x80004002);
        if (hr.IsError)
        {
            var entry = $"{name} (0x{hr.UValue:X8})";
            if (!_rejectedSettings.Contains(entry))
                _rejectedSettings.Add(entry);
        }
    }

    private static VARIANT UInt32Variant(uint value)
    {
        var variant = default(VARIANT);
        variant.Anonymous.Anonymous.vt = VARENUM.VT_UI4;
        variant.Anonymous.Anonymous.Anonymous.ulVal = value;
        return variant;
    }

    private static VARIANT BoolVariant(bool value)
    {
        var variant = default(VARIANT);
        variant.Anonymous.Anonymous.vt = VARENUM.VT_BOOL;
        variant.Anonymous.Anonymous.Anonymous.boolVal = new VARIANT_BOOL(value ? (short)-1 : (short)0);
        return variant;
    }

    private static IComObject<IMFSample> CreateOutputSample(uint size)
    {
        Functions.MFCreateMemoryBuffer(size, out var buffer).ThrowOnError();
        Functions.MFCreateSample(out var sample).ThrowOnError();
        using var outputBuffer = new ComObject<IMFMediaBuffer>(buffer);
        var outputSample = new ComObject<IMFSample>(sample);
        outputSample.Object.AddBuffer(outputBuffer.Object).ThrowOnError();
        return outputSample;
    }

    private static IComObject<IMFActivate> SelectTransform(uint vendorId, out string name)
    {
        var wanted = $"VEN_{vendorId:X4}";
        IComObject<IMFActivate>? selected = null;
        name = "";
        foreach (var activate in EnumerateActivates())
        {
            var vendor = ReadString(activate.Object, Constants.MFT_ENUM_HARDWARE_VENDOR_ID_Attribute);
            if (selected is null && vendor.Equals(wanted, StringComparison.OrdinalIgnoreCase))
            {
                selected = activate;
                name = ReadString(activate.Object, Constants.MFT_FRIENDLY_NAME_Attribute);
                continue;
            }

            activate.Dispose();
        }

        return selected ?? throw new NotSupportedException($"No hardware AV1 encoder transform is registered for vendor {wanted}.");
    }

    private static List<IComObject<IMFActivate>> EnumerateActivates()
    {
        var input = new MFT_REGISTER_TYPE_INFO { guidMajorType = Constants.MFMediaType_Video, guidSubtype = Constants.MFVideoFormat_NV12 };
        var output = new MFT_REGISTER_TYPE_INFO { guidMajorType = Constants.MFMediaType_Video, guidSubtype = Constants.MFVideoFormat_AV1 };
        const uint flags = (uint)(MFT_ENUM_FLAG.MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG.MFT_ENUM_FLAG_SORTANDFILTER);
        Functions.MFTEnumEx(Constants.MFT_CATEGORY_VIDEO_ENCODER, flags, (nint)(&input), (nint)(&output), out var array, out var count).ThrowOnError();

        var activates = new List<IComObject<IMFActivate>>((int)count);
        try
        {
            for (var i = 0; i < count; i++)
                activates.Add(ComInterop.Wrap<IMFActivate>(Marshal.ReadIntPtr(array, i * IntPtr.Size)));
        }
        finally
        {
            Marshal.FreeCoTaskMem(array);
        }

        return activates;
    }

    private static string ReadString(IMFAttributes attributes, Guid key)
    {
        if (attributes.GetAllocatedString(key, out var value, out _).IsError)
            return "";

        return value.ToStringAndDispose() ?? "";
    }

    public void Dispose()
    {
        if (_transform is not null)
        {
            _transform.Object.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
            _transform.Object.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_COMMAND_FLUSH, 0);
        }

        _ownedOutputSample?.Dispose();
        _activate?.Object.ShutdownObject();
        _transform?.Dispose();
        _deviceManager?.Dispose();
        _activate?.Dispose();
    }
}
