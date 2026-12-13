using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Quadrant.Codec.Av1;

public sealed record Av1EncoderOptions
{
    public required uint Width { get; init; }

    public required uint Height { get; init; }

    public uint FrameRateNumerator { get; init; } = 60;

    public uint FrameRateDenominator { get; init; } = 1;

    public required long BitrateBps { get; init; }

    /// <summary>
    /// VBV buffer size in frames at the target bitrate. NVIDIA starves key frames below about 16 frames (the bottom of
    /// the picture gets almost no bits), so bound per-frame size with <see cref="MaxFrameSizeFrames"/> instead.
    /// </summary>
    public double VbvFrames { get; init; } = 16;

    /// <summary>AV1 qindex (1..255) the rate controller starts from; 0 leaves it to the driver.</summary>
    public uint InitialQp { get; init; }

    /// <summary>Initial VBV fullness as a fraction of its capacity.</summary>
    public double InitialVbvFullness { get; init; } = 1;

    /// <summary>Hard cap on a single frame, in frame budgets at the target bitrate; 0 leaves it to the VBV.</summary>
    public double MaxFrameSizeFrames { get; init; }

    /// <summary>Tile columns and rows; each must be a power of two.</summary>
    public uint TileColumns { get; init; } = 1;

    public uint TileRows { get; init; } = 1;

    /// <summary>
    /// Length in frames of a continuous row-based intra refresh wave; 0 disables it. With refresh on, a lost
    /// frame heals within one wave without a key frame.
    /// </summary>
    public uint IntraRefreshFrames { get; init; }

    /// <summary>Media Foundation only: long-term reference slots for loss recovery; 0 disables LTR.</summary>
    public int LtrFrames { get; init; }

    /// <summary>Media Foundation only: a frame is marked into the next LTR slot every this many frames.</summary>
    public int LtrMarkInterval { get; init; } = 8;

    /// <summary>
    /// Reconstructed frames kept for loss recovery (2..7). Frame n lives in AV1 reference slot n mod this value, counted
    /// from the last key frame, so <see cref="D3D12Av1Encoder.RecoverFrom"/> can predict from any of the last ReferenceFrames frames.
    /// The encoder allocates one texture more than this for the frame being written. Intel drivers mis-encode from
    /// the first reuse of a slot when all eight AV1 slots hold distinct frames, so at least one slot follows the newest frame.
    /// </summary>
    public int ReferenceFrames { get; init; } = 4;

    /// <summary>Frames that can be in flight at once (1..4); each has its own command allocator and output buffers.</summary>
    public int PipelineDepth { get; init; } = 2;

    public Av1RateControl RateControl { get; init; }

    /// <summary>
    /// The driver's encode speed setting, or null for its default. Intel drivers encode fastest at 0, about a third
    /// faster than their default for about a fifth more bits at the same quantizer.
    /// </summary>
    public uint? QualityVsSpeed { get; init; }

    public double FrameRate => (double)FrameRateNumerator / FrameRateDenominator;
}

public enum Av1RateControl
{
    /// <summary>The driver's CBR, bounded by the VBV and frame size options.</summary>
    DriverCbr,

    /// <summary>
    /// The encoder picks each frame's quantizer from recent frame sizes. For drivers whose rate control ignores bitrate
    /// changes and size limits and pads static frames to the budget (Intel), which also starves small changes such as
    /// typing of quality. The VBV and frame size options do not apply.
    /// </summary>
    PerFrameQp,
}

/// <param name="FrameNumber">Sequence number of this frame since the encoder was created.</param>
/// <param name="ReferenceFrame">Frame this one predicts from, or -1 for a key frame.</param>
/// <param name="Length">Bytes of the temporal unit in <see cref="D3D12Av1Encoder.EncodedData"/>.</param>
/// <param name="GpuTicks">Stopwatch ticks from submission until collection saw the encode and metadata resolve complete, including time queued behind earlier frames.</param>
public readonly record struct Av1EncodedFrame(long FrameNumber, long ReferenceFrame, int Length, bool IsKeyFrame, long GpuTicks, long AssembleTicks, ulong AverageQp, int TileCount);

/// <summary>
/// Low-delay AV1 encoder on the D3D12 video encode API: a single forward reference per frame (no B frames), CBR rate
/// control and reference-based loss recovery. <see cref="Submit"/> records and submits a frame while up to
/// <see cref="Av1EncoderOptions.PipelineDepth"/> frames are in flight; <see cref="Collect"/> returns complete temporal
/// units in submission order, with headers written on the CPU. <see cref="Encode"/> does both. Neither allocates.
/// <see cref="Submit"/> and <see cref="Collect"/> may run on two threads, one each; every other member belongs to the
/// submitting thread, apart from <see cref="WaitForOutput"/>, <see cref="EncodedData"/> and <see cref="FramesInFlight"/>.
/// </summary>
public sealed unsafe class D3D12Av1Encoder : IDisposable
{
    private const uint UnusedReferenceSlot = 0xFF;
    private const byte OrderHintBits = 8;
    private const int MaxPipelineDepth = 4;

    private const D3D12_VIDEO_ENCODER_CODEC Codec = D3D12_VIDEO_ENCODER_CODEC.D3D12_VIDEO_ENCODER_CODEC_AV1;
    private const DXGI_FORMAT InputFormat = DXGI_FORMAT.DXGI_FORMAT_NV12;
    private const D3D12_COMMAND_LIST_TYPE VideoEncode = D3D12_COMMAND_LIST_TYPE.D3D12_COMMAND_LIST_TYPE_VIDEO_ENCODE;

    private readonly ID3D12VideoDevice3 _videoDevice;
    private readonly Av1EncoderOptions _options;
    private readonly Av1EncoderCapabilities _caps;
    private readonly NativeState* _state;
    private readonly Av1QpController? _qp;
    private readonly D3D12Queue _queue;
    private readonly IComObject<ID3D12VideoEncoder> _encoder;
    private readonly IComObject<ID3D12VideoEncoderHeap> _heap;
    private readonly nint _encoderPtr;
    private readonly nint _heapPtr;
    private readonly FrameContext[] _contexts;
    private readonly IComObject<ID3D12VideoEncodeCommandList2> _commandList;
    private readonly nint _commandListPtr;
    private readonly IComObject<ID3D12Resource>[] _dpbResources;
    private readonly DpbTexture[] _dpb;
    private readonly RefSlot[] _slots = new RefSlot[Av1Obu.NumRefFrames];
    private readonly D3D12_RESOURCE_BARRIER[] _barriers = new D3D12_RESOURCE_BARRIER[24];
    private readonly int[] _listed;
    private readonly int[] _listPosition;
    private int _listedCount;
    private readonly Av1TileSlice[] _tiles;
    private readonly byte[] _output;
    private readonly ulong _bitstreamCapacity;
    private readonly ulong _resolvedMetadataSize;
    private readonly D3D12_VIDEO_ENCODER_FRAME_SUBREGION_LAYOUT_MODE _layoutMode;
    private readonly D3D12_VIDEO_ENCODER_AV1_INTERPOLATION_FILTERS _interpolationFilter;
    private readonly Av1SequenceHeader _sequenceHeader;
    private readonly bool _autoSegmentation;

    private Av1RefOrderHints _refOrderHints;
    private uint _pictureIndex;
    private long _frameNumber;
    private long _recoverFrom = -1;
    private long _keyFrame;
    private int _outputLength;
    private bool _rateControlChanged;
    private bool _vbvEnabled;
    private uint _intraRefreshIndex;
    private int _submitIndex;
    private int _collectIndex;
    private int _inFlight;

    public D3D12Av1Encoder(ID3D12Device device, Av1EncoderOptions options)
    {
        if (!BitOperations.IsPow2(options.TileColumns) || !BitOperations.IsPow2(options.TileRows))
            throw new ArgumentException("Tile columns and rows must be powers of two.", nameof(options));

        if (options.ReferenceFrames is < 2 or >= Av1Obu.NumRefFrames)
            throw new ArgumentException("Reference frames must be between 2 and 7.", nameof(options));

        if (options.PipelineDepth is < 1 or > MaxPipelineDepth)
            throw new ArgumentException($"Pipeline depth must be between 1 and {MaxPipelineDepth}.", nameof(options));

        _options = options;
        _qp = options.RateControl == Av1RateControl.PerFrameQp ? new Av1QpController(options.BitrateBps, options.FrameRate) : null;
        _vbvEnabled = _qp is null && options.VbvFrames > 0;
        _dpb = new DpbTexture[options.ReferenceFrames + 1];
        _listed = new int[options.ReferenceFrames];
        _listPosition = new int[_dpb.Length];
        for (var i = 0; i < _slots.Length; i++)
            _slots[i] = new RefSlot { FrameNumber = -1, Texture = -1 };
        _videoDevice = ComInterop.As<ID3D12VideoDevice3>(device) ?? throw new NotSupportedException("This adapter has no D3D12 video encoding.");
        _caps = Av1EncoderCapabilities.Probe(_videoDevice);
        if (!_caps.MainProfileSupported || !_caps.Nv12Input)
            throw new NotSupportedException("This adapter cannot encode AV1 Main profile from NV12.");

        if (options.IntraRefreshFrames > 0 && !_caps.RowIntraRefresh)
            throw new NotSupportedException("This adapter does not support row-based intra refresh for AV1.");

        _state = (NativeState*)NativeMemory.AllocZeroed((nuint)sizeof(NativeState));
        try
        {
            _state->Profile = D3D12_VIDEO_ENCODER_AV1_PROFILE.D3D12_VIDEO_ENCODER_AV1_PROFILE_MAIN;
            _state->Level = Av1Level.Select(options.Width, options.Height, options.FrameRate, options.BitrateBps, _caps.MaxLevel);
            _state->CodecConfig = new D3D12_VIDEO_ENCODER_AV1_CODEC_CONFIGURATION
            {
                FeatureFlags = SelectFeatures(_caps),
                OrderHintBitsMinus1 = OrderHintBits - 1,
            };
            _state->Gop = new D3D12_VIDEO_ENCODER_AV1_SEQUENCE_STRUCTURE { IntraDistance = 0, InterFramePeriod = 1 };
            _state->Resolution = new D3D12_VIDEO_ENCODER_PICTURE_RESOLUTION_DESC { Width = options.Width, Height = options.Height };
            SetRateControl(options.BitrateBps);
            if (_qp is not null)
            {
                var qp = _qp.Next(keyFrame: true);
                _state->Cqp = new D3D12_VIDEO_ENCODER_RATE_CONTROL_CQP1
                {
                    ConstantQP_FullIntracodedFrame = qp,
                    ConstantQP_InterPredictedFrame_PrevRefOnly = qp,
                    ConstantQP_InterPredictedFrame_BiDirectionalRef = qp,
                    QualityVsSpeed = options.QualityVsSpeed ?? 0,
                };
            }

            _layoutMode = options.TileColumns * options.TileRows == 1
                ? D3D12_VIDEO_ENCODER_FRAME_SUBREGION_LAYOUT_MODE.D3D12_VIDEO_ENCODER_FRAME_SUBREGION_LAYOUT_MODE_FULL_FRAME
                : D3D12_VIDEO_ENCODER_FRAME_SUBREGION_LAYOUT_MODE.D3D12_VIDEO_ENCODER_FRAME_SUBREGION_LAYOUT_MODE_UNIFORM_GRID_PARTITION;
            ConfigureTiles(options);

            _autoSegmentation = (_state->CodecConfig.FeatureFlags & D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAGS.D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAG_AUTO_SEGMENTATION) != 0;
            _interpolationFilter = SelectInterpolationFilter(_caps.Configuration.SupportedInterpolationFilters);
            _sequenceHeader = BuildSequenceHeader(options, _state->Level, _state->CodecConfig.FeatureFlags);

            var supportFlags = CheckSupport();
            var requirements = QueryResourceRequirements();

            var encoderDesc = new D3D12_VIDEO_ENCODER_DESC
            {
                EncodeCodec = Codec,
                EncodeProfile = ProfileDesc(),
                InputFormat = InputFormat,
                CodecConfiguration = CodecConfigDesc(),
                MaxMotionEstimationPrecision = D3D12_VIDEO_ENCODER_MOTION_ESTIMATION_PRECISION_MODE.D3D12_VIDEO_ENCODER_MOTION_ESTIMATION_PRECISION_MODE_MAXIMUM,
            };
            _videoDevice.CreateVideoEncoder(encoderDesc, typeof(ID3D12VideoEncoder).GUID, out var encoderPtr).ThrowOnError();
            _encoder = ComInterop.Wrap<ID3D12VideoEncoder>(encoderPtr);
            _encoderPtr = ComInterop.InterfacePointer(_encoder);

            var heapDesc = new D3D12_VIDEO_ENCODER_HEAP_DESC
            {
                EncodeCodec = Codec,
                EncodeProfile = ProfileDesc(),
                EncodeLevel = LevelDesc(),
                ResolutionsListCount = 1,
                pResolutionList = (nint)(&_state->Resolution),
            };
            _videoDevice.CreateVideoEncoderHeap(heapDesc, typeof(ID3D12VideoEncoderHeap).GUID, out var heapPtr).ThrowOnError();
            _heap = ComInterop.Wrap<ID3D12VideoEncoderHeap>(heapPtr);
            _heapPtr = ComInterop.InterfacePointer(_heap);

            _queue = new D3D12Queue(device, VideoEncode);
            _dpbResources = CreateDpb(device, options, supportFlags);

            var alignment = Math.Max(requirements.CompressedBitstreamBufferAccessAlignment, 1u);
            _bitstreamCapacity = AlignUp(((ulong)options.Width * options.Height * 3 / 2) + (64 * 1024), alignment);

            var maxTiles = (int)(options.TileColumns * options.TileRows);
            _resolvedMetadataSize = (ulong)(sizeof(D3D12_VIDEO_ENCODER_OUTPUT_METADATA) + (maxTiles * sizeof(D3D12_VIDEO_ENCODER_FRAME_SUBREGION_METADATA)) +
                sizeof(D3D12_VIDEO_ENCODER_AV1_PICTURE_CONTROL_SUBREGIONS_LAYOUT_DATA_TILES) + sizeof(D3D12_VIDEO_ENCODER_AV1_POST_ENCODE_VALUES));

            _contexts = new FrameContext[options.PipelineDepth];
            for (var i = 0; i < _contexts.Length; i++)
                _contexts[i] = new FrameContext(device, _bitstreamCapacity, requirements.MaxEncoderOutputMetadataBufferSize, _resolvedMetadataSize);

            // Every frame records into one command list, which can be reset as soon as it is submitted; Intel drivers fail
            // on a fourth video encode list.
            device.CreateCommandList(0, VideoEncode, _contexts[0].Allocator.Object, null, typeof(ID3D12VideoEncodeCommandList2).GUID, out var listPtr).ThrowOnError();
            _commandList = ComInterop.Wrap<ID3D12VideoEncodeCommandList2>(listPtr);
            _commandList.Object.Close().ThrowOnError();
            _commandListPtr = ComInterop.InterfacePointer(_commandList);

            _tiles = new Av1TileSlice[maxTiles];
            _output = new byte[_bitstreamCapacity + 4096];
            SupportFlags = supportFlags;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public D3D12_VIDEO_ENCODER_SUPPORT_FLAGS SupportFlags { get; }

    public D3D12_VIDEO_ENCODER_AV1_LEVEL_TIER_CONSTRAINTS Level => _state->Level;

    public bool VbvSizesApplied => _vbvEnabled;

    public Av1SequenceHeader SequenceHeader => _sequenceHeader;

    /// <summary>The temporal unit assembled by the last <see cref="Collect"/> or <see cref="Encode"/> call.</summary>
    public ReadOnlySpan<byte> EncodedData => _output.AsSpan(0, _outputLength);

    public int PipelineDepth => _contexts.Length;

    /// <summary>Frames submitted and not yet collected.</summary>
    public int FramesInFlight => Volatile.Read(ref _inFlight);

    /// <summary>Changes the target bitrate from the next frame, without resetting the encoder.</summary>
    public void SetBitrate(long bitrateBps)
    {
        SetRateControl(bitrateBps);
        if (_qp is not null)
        {
            _qp.SetBitrate(bitrateBps);
            return;
        }

        // The first frame starts with the new rate control; Intel drivers drop a first frame flagged as changing it.
        _rateControlChanged = _frameNumber > 0;
    }

    /// <summary>
    /// Makes the next frame predict from <paramref name="lastGoodFrame"/>, the newest frame the receiver decoded
    /// correctly. Returns false when that frame has left the reference buffer; the next frame is then a key frame.
    /// </summary>
    public bool RecoverFrom(long lastGoodFrame)
    {
        _recoverFrom = lastGoodFrame;
        return IsReferenceAvailable(lastGoodFrame);
    }

    /// <summary>Encodes one frame and waits for it: <see cref="Submit"/> then <see cref="Collect"/>, with nothing else in flight.</summary>
    /// <param name="input">An ID3D12Resource pointer to an NV12 texture in the COMMON state.</param>
    public Av1EncodedFrame Encode(nint input, bool forceKeyFrame = false)
    {
        if (FramesInFlight > 0)
            throw new InvalidOperationException("Encode waits for its own frame; collect the frames in flight first.");

        Submit(input, forceKeyFrame);
        return Collect();
    }

    /// <summary>
    /// Records and submits an encode without waiting for it, and returns its frame number. The next frame can be
    /// recorded while this one runs on the GPU; at most <see cref="PipelineDepth"/> frames are in flight.
    /// </summary>
    /// <param name="input">An ID3D12Resource pointer to an NV12 texture in the COMMON state, kept alive and unchanged until the frame is collected.</param>
    /// <param name="waitFence">An ID3D12Fence pointer the encode waits for on the GPU, such as the one marking the input's conversion; 0 for none.</param>
    /// <param name="waitValue">The value <paramref name="waitFence"/> must reach.</param>
    public long Submit(nint input, bool forceKeyFrame = false, nint waitFence = 0, ulong waitValue = 0)
    {
        if (FramesInFlight == _contexts.Length)
            throw new InvalidOperationException("Every pipeline slot holds a frame; collect one first.");

        var context = _contexts[_submitIndex];
        var frameNumber = _frameNumber;
        var referenceFrame = _recoverFrom >= 0 ? _recoverFrom : frameNumber - 1;
        _recoverFrom = -1;

        var keyFrame = forceKeyFrame || !IsReferenceAvailable(referenceFrame);
        if (keyFrame)
        {
            _pictureIndex = 0;
            _intraRefreshIndex = 0;
            _keyFrame = frameNumber;
            referenceFrame = -1;
        }

        var referenceSlot = keyFrame ? -1 : SlotOf(referenceFrame);
        var reconSlot = SlotOf(frameNumber);
        var reconTexture = FreeTexture();
        ListReferences(keyFrame);
        var orderHint = _pictureIndex & ((1u << OrderHintBits) - 1);
        FillPictureControl(context.Picture, keyFrame, orderHint, referenceSlot, reconSlot);
        RecordCommands(context, input, reconTexture);

        // The frame header signals the slot order hints as they are before this frame refreshes them.
        context.FrameNumber = frameNumber;
        context.ReferenceFrame = referenceFrame;
        context.KeyFrame = keyFrame;
        context.OrderHint = orderHint;
        context.RefOrderHints = _refOrderHints;
        context.SubmittedTicks = Stopwatch.GetTimestamp();
        if (waitFence != 0)
            _queue.WaitOnGpu(waitFence, waitValue);

        context.FenceValue = _queue.Execute(_commandListPtr);
        _submitIndex = (_submitIndex + 1) % _contexts.Length;
        Interlocked.Increment(ref _inFlight);

        var refreshed = new RefSlot
        {
            FrameNumber = frameNumber,
            Texture = reconTexture,
            OrderHint = orderHint,
            PictureIndex = _pictureIndex,
            FrameType = context.Picture->FrameType,
        };
        for (var i = 0; i < Av1Obu.NumRefFrames; i++)
        {
            if ((context.Picture->RefreshFrameFlags & (1u << i)) != 0)
            {
                _slots[i] = refreshed;
                _refOrderHints[i] = (byte)orderHint;
            }
        }

        _frameNumber++;
        _pictureIndex++;
        _rateControlChanged = false;
        return frameNumber;
    }

    /// <summary>
    /// Waits for the oldest frame in flight until the <see cref="Stopwatch"/> timestamp <paramref name="deadline"/>
    /// (<see cref="long.MaxValue"/> for no deadline); true when <see cref="Collect"/> would not block.
    /// </summary>
    public bool WaitForOutput(long deadline) =>
        FramesInFlight > 0 && _queue.WaitUntil(_contexts[_collectIndex].FenceValue, deadline);

    /// <summary>Waits for the oldest frame in flight and assembles its temporal unit into <see cref="EncodedData"/>.</summary>
    public Av1EncodedFrame Collect()
    {
        if (FramesInFlight == 0)
            throw new InvalidOperationException("No frame is in flight.");

        var context = _contexts[_collectIndex];
        _queue.Wait(context.FenceValue);
        var completed = Stopwatch.GetTimestamp();
        var length = AssembleTemporalUnit(context, out var averageQp, out var tileCount);
        var assembled = Stopwatch.GetTimestamp();
        _outputLength = length;
        _qp?.Observe(length, context.KeyFrame, (uint)context.Picture->Quantization.BaseQIndex, context.SubmittedTicks);

        var frame = new Av1EncodedFrame(context.FrameNumber, context.ReferenceFrame, length, context.KeyFrame, completed - context.SubmittedTicks, assembled - completed, averageQp, tileCount);

        // The slot is free for Submit only once everything in it has been read.
        _collectIndex = (_collectIndex + 1) % _contexts.Length;
        Interlocked.Decrement(ref _inFlight);
        return frame;
    }

    /// <summary>
    /// Frames count slots from the last key frame, which fills every slot, so the key frame is referenced through
    /// slot 0. Intel drivers drop the first inter frame after a key frame that references any other slot.
    /// </summary>
    private int SlotOf(long frameNumber) => (int)((frameNumber - _keyFrame) % _options.ReferenceFrames);

    private bool IsHeld(int texture)
    {
        for (var slot = 0; slot < _slots.Length; slot++)
        {
            if (_slots[slot].Texture == texture)
                return true;
        }

        return false;
    }

    /// <summary>
    /// A texture no reference slot holds, for this frame's reconstruction. Writing into a texture a slot still holds
    /// makes Intel drivers mis-encode, so the pool has one texture more than there are reference frames.
    /// </summary>
    private int FreeTexture()
    {
        for (var texture = 0; texture < _dpb.Length; texture++)
        {
            if (!IsHeld(texture))
                return texture;
        }

        throw new InvalidOperationException("Every DPB texture is held by a reference slot.");
    }

    /// <summary>Inter frames list each texture a reference slot holds; the reconstruction target is never among them.</summary>
    private void ListReferences(bool keyFrame)
    {
        _listedCount = 0;
        if (keyFrame)
            return;

        for (var texture = 0; texture < _dpb.Length; texture++)
        {
            if (!IsHeld(texture))
                continue;

            _listPosition[texture] = _listedCount;
            _listed[_listedCount++] = texture;
        }
    }

    private bool IsReferenceAvailable(long frameNumber) =>
        frameNumber >= _keyFrame && frameNumber < _frameNumber && _slots[SlotOf(frameNumber)].FrameNumber == frameNumber;

    private void FillPictureControl(D3D12_VIDEO_ENCODER_AV1_PICTURE_CONTROL_CODEC_DATA* picture, bool keyFrame, uint orderHint, int referenceSlot, int reconSlot)
    {
        ref var pic = ref *picture;
        pic = default;
        pic.FrameType = keyFrame ? D3D12_VIDEO_ENCODER_AV1_FRAME_TYPE.D3D12_VIDEO_ENCODER_AV1_FRAME_TYPE_KEY_FRAME : D3D12_VIDEO_ENCODER_AV1_FRAME_TYPE.D3D12_VIDEO_ENCODER_AV1_FRAME_TYPE_INTER_FRAME;
        if (_qp is not null)
        {
            // Intel drivers take the quantizer from the picture; the constant QP carries it for drivers that read that.
            var qp = _qp.Next(keyFrame);
            pic.Quantization.BaseQIndex = qp;
            if (_frameNumber > 0 && qp != _state->Cqp.ConstantQP_FullIntracodedFrame)
                _rateControlChanged = true;

            _state->Cqp.ConstantQP_FullIntracodedFrame = qp;
            _state->Cqp.ConstantQP_InterPredictedFrame_PrevRefOnly = qp;
            _state->Cqp.ConstantQP_InterPredictedFrame_BiDirectionalRef = qp;
        }

        if (_autoSegmentation)
            pic.Flags = D3D12_VIDEO_ENCODER_AV1_PICTURE_CONTROL_FLAGS.D3D12_VIDEO_ENCODER_AV1_PICTURE_CONTROL_FLAG_ENABLE_FRAME_SEGMENTATION_AUTO;

        pic.CompoundPredictionType = D3D12_VIDEO_ENCODER_AV1_COMP_PREDICTION_TYPE.D3D12_VIDEO_ENCODER_AV1_COMP_PREDICTION_TYPE_SINGLE_REFERENCE;
        pic.InterpolationFilter = _interpolationFilter;
        pic.TxMode = SelectTxMode(_caps.Configuration.SupportedTxModes[(int)pic.FrameType]);
        pic.SuperResDenominator = 8;
        pic.OrderHint = orderHint;
        pic.PictureIndex = _pictureIndex;
        pic.PrimaryRefFrame = keyFrame ? Av1Obu.PrimaryRefNone : 0u;

        // Slots past ReferenceFrames follow the newest frame, so they never hold a texture the pool needs back.
        pic.RefreshFrameFlags = keyFrame ? Av1Obu.AllFrames : (1u << reconSlot) | (Av1Obu.AllFrames & ~((1u << _options.ReferenceFrames) - 1));

        // Every slot is described with what it holds before this frame; every reference (LAST..ALTREF) points at the chosen slot.
        for (var slot = 0; slot < Av1Obu.NumRefFrames; slot++)
        {
            ref var descriptor = ref pic.ReferenceFramesReconPictureDescriptors[slot];
            ref var held = ref _slots[slot];
            if (keyFrame || held.FrameNumber < 0)
            {
                descriptor.ReconstructedPictureResourceIndex = UnusedReferenceSlot;
                continue;
            }

            descriptor.ReconstructedPictureResourceIndex = (uint)_listPosition[held.Texture];
            descriptor.FrameType = held.FrameType;
            descriptor.OrderHint = held.OrderHint;
            descriptor.PictureIndex = held.PictureIndex;
        }

        if (!keyFrame)
        {
            for (var i = 0; i < Av1Obu.RefsPerFrame; i++)
                pic.ReferenceIndices[i] = (uint)referenceSlot;
        }
    }

    private void RecordCommands(FrameContext context, nint input, int reconTexture)
    {
        // The allocator's previous frame has completed: Submit reuses a context only after Collect waited for it.
        D3D12Vtable.ResetAllocator(context.AllocatorPtr).ThrowOnError();
        var list = _commandListPtr;
        D3D12Vtable.ResetVideoEncodeList(list, context.AllocatorPtr).ThrowOnError();

        var opaque = context.OpaqueMetadataPtr;
        ref var recon = ref _dpb[reconTexture];

        var count = 0;
        _barriers[count++] = D3D12Resources.Transition(input, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ);
        _barriers[count++] = D3D12Resources.Transition(opaque, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_VIDEO_ENCODE_WRITE);
        count = AddSlotBarriers(count, recon, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_VIDEO_ENCODE_WRITE);
        for (var i = 0; i < _listedCount; i++)
            count = AddSlotBarriers(count, _dpb[_listed[i]], D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_COMMON, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ);
        FlushBarriers(list, count);

        var references = default(D3D12_VIDEO_ENCODE_REFERENCE_FRAMES);
        if (_listedCount > 0)
        {
            for (var i = 0; i < _listedCount; i++)
            {
                ref var frame = ref _dpb[_listed[i]];
                _state->ReferenceTextures[i] = frame.Resource;
                _state->ReferenceSubresources[i] = frame.Subresource;
            }

            references.NumTexture2Ds = (uint)_listedCount;
            references.ppTexture2Ds = (nint)_state->ReferenceTextures;
            references.pSubresources = recon.IsArraySlice ? (nint)_state->ReferenceSubresources : 0;
        }

        var sequenceFlags = _rateControlChanged
            ? D3D12_VIDEO_ENCODER_SEQUENCE_CONTROL_FLAGS.D3D12_VIDEO_ENCODER_SEQUENCE_CONTROL_FLAG_RATE_CONTROL_CHANGE
            : D3D12_VIDEO_ENCODER_SEQUENCE_CONTROL_FLAGS.D3D12_VIDEO_ENCODER_SEQUENCE_CONTROL_FLAG_NONE;

        // Inter frames cycle through continuous refresh waves; each wave starts with a refresh request.
        var intraRefresh = default(D3D12_VIDEO_ENCODER_INTRA_REFRESH);
        var intraRefreshIndex = 0u;
        if (_options.IntraRefreshFrames > 0 && _listedCount > 0)
        {
            intraRefresh = new D3D12_VIDEO_ENCODER_INTRA_REFRESH
            {
                Mode = D3D12_VIDEO_ENCODER_INTRA_REFRESH_MODE.D3D12_VIDEO_ENCODER_INTRA_REFRESH_MODE_ROW_BASED,
                IntraRefreshDuration = _options.IntraRefreshFrames,
            };
            intraRefreshIndex = _intraRefreshIndex;
            if (intraRefreshIndex == 0)
                sequenceFlags |= D3D12_VIDEO_ENCODER_SEQUENCE_CONTROL_FLAGS.D3D12_VIDEO_ENCODER_SEQUENCE_CONTROL_FLAG_REQUEST_INTRA_REFRESH;

            _intraRefreshIndex = (_intraRefreshIndex + 1) % _options.IntraRefreshFrames;
        }

        var inputArgs = new D3D12_VIDEO_ENCODER_ENCODEFRAME_INPUT_ARGUMENTS
        {
            SequenceControlDesc = new D3D12_VIDEO_ENCODER_SEQUENCE_CONTROL_DESC
            {
                Flags = sequenceFlags,
                IntraRefreshConfig = intraRefresh,
                RateControl = RateControlDesc(),
                PictureTargetResolution = _state->Resolution,
                SelectedLayoutMode = _layoutMode,
                FrameSubregionsLayoutData = TilesDesc(),
                CodecGopSequence = GopDesc(),
            },
            PictureControlDesc = new D3D12_VIDEO_ENCODER_PICTURE_CONTROL_DESC
            {
                IntraRefreshFrameIndex = intraRefreshIndex,
                Flags = D3D12_VIDEO_ENCODER_PICTURE_CONTROL_FLAGS.D3D12_VIDEO_ENCODER_PICTURE_CONTROL_FLAG_USED_AS_REFERENCE_PICTURE,
                PictureControlCodecData = PictureDesc(context),
                ReferenceFrames = references,
            },
            pInputFrame = input,
        };

        var outputArgs = new D3D12_VIDEO_ENCODER_ENCODEFRAME_OUTPUT_ARGUMENTS
        {
            Bitstream = new D3D12_VIDEO_ENCODER_COMPRESSED_BITSTREAM { pBuffer = context.BitstreamPtr },
            ReconstructedPicture = new D3D12_VIDEO_ENCODER_RECONSTRUCTED_PICTURE
            {
                pReconstructedPicture = recon.Resource,
                ReconstructedPictureSubresource = recon.IsArraySlice ? recon.Subresource : 0,
            },
            EncoderOutputMetadata = new D3D12_VIDEO_ENCODER_ENCODE_OPERATION_METADATA_BUFFER { pBuffer = opaque },
        };
        D3D12Vtable.EncodeFrame(list, _encoderPtr, _heapPtr, &inputArgs, &outputArgs);

        count = 0;
        _barriers[count++] = D3D12Resources.Transition(opaque, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_VIDEO_ENCODE_WRITE, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ);
        _barriers[count++] = D3D12Resources.Transition(input, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_COMMON);
        FlushBarriers(list, count);

        var resolveInput = new D3D12_VIDEO_ENCODER_RESOLVE_METADATA_INPUT_ARGUMENTS
        {
            EncoderCodec = Codec,
            EncoderProfile = ProfileDesc(),
            EncoderInputFormat = InputFormat,
            EncodedPictureEffectiveResolution = _state->Resolution,
            HWLayoutMetadata = new D3D12_VIDEO_ENCODER_ENCODE_OPERATION_METADATA_BUFFER { pBuffer = opaque },
        };
        var resolveOutput = new D3D12_VIDEO_ENCODER_RESOLVE_METADATA_OUTPUT_ARGUMENTS
        {
            ResolvedLayoutMetadata = new D3D12_VIDEO_ENCODER_ENCODE_OPERATION_METADATA_BUFFER { pBuffer = context.ResolvedMetadataPtr },
        };
        D3D12Vtable.ResolveEncoderOutputMetadata(list, &resolveInput, &resolveOutput);

        count = 0;
        _barriers[count++] = D3D12Resources.Transition(opaque, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_COMMON);
        count = AddSlotBarriers(count, recon, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_VIDEO_ENCODE_WRITE, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_COMMON);
        for (var i = 0; i < _listedCount; i++)
            count = AddSlotBarriers(count, _dpb[_listed[i]], D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_VIDEO_ENCODE_READ, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_COMMON);
        FlushBarriers(list, count);

        D3D12Vtable.CloseVideoEncodeList(list).ThrowOnError();
    }

    private void FlushBarriers(nint list, int count)
    {
        fixed (D3D12_RESOURCE_BARRIER* barriers = _barriers)
            D3D12Vtable.VideoEncodeResourceBarrier(list, (uint)count, barriers);
    }

    private int AddSlotBarriers(int count, in DpbTexture slot, D3D12_RESOURCE_STATES before, D3D12_RESOURCE_STATES after)
    {
        if (!slot.IsArraySlice)
        {
            _barriers[count++] = D3D12Resources.Transition(slot.Resource, before, after);
            return count;
        }

        // Texture array slices: transition the luma and chroma plane subresources of this slice only.
        _barriers[count++] = D3D12Resources.Transition(slot.Resource, before, after, slot.Subresource);
        _barriers[count++] = D3D12Resources.Transition(slot.Resource, before, after, slot.Subresource + (uint)_dpb.Length);
        return count;
    }

    private int AssembleTemporalUnit(FrameContext context, out ulong averageQp, out int tileCount)
    {
        var resolved = (byte*)D3D12Resources.Map(context.ResolvedMetadataPtr, _resolvedMetadataSize);
        try
        {
            var metadata = (D3D12_VIDEO_ENCODER_OUTPUT_METADATA*)resolved;
            if (metadata->EncodeErrorFlags != 0)
                throw new InvalidOperationException($"AV1 encode failed: {(D3D12_VIDEO_ENCODER_ENCODE_ERROR_FLAGS)metadata->EncodeErrorFlags}");

            tileCount = (int)metadata->WrittenSubregionsCount;
            if (tileCount < 1 || tileCount > _tiles.Length)
                throw new InvalidOperationException($"Encoder wrote {tileCount} tiles, expected 1..{_tiles.Length}.");

            var subregions = (D3D12_VIDEO_ENCODER_FRAME_SUBREGION_METADATA*)(metadata + 1);
            var tiles = (D3D12_VIDEO_ENCODER_AV1_PICTURE_CONTROL_SUBREGIONS_LAYOUT_DATA_TILES*)(subregions + tileCount);
            var postEncode = (D3D12_VIDEO_ENCODER_AV1_POST_ENCODE_VALUES*)(tiles + 1);
            // Intel drivers report no average; the frame's base quantizer stands in for it.
            averageQp = metadata->EncodeStats.AverageQP != 0 ? metadata->EncodeStats.AverageQP : postEncode->Quantization.BaseQIndex;

            long offset = 0;
            for (var i = 0; i < tileCount; i++)
            {
                _tiles[i] = new Av1TileSlice((int)(offset + (long)subregions[i].bStartOffset), (int)(subregions[i].bSize - subregions[i].bStartOffset));
                offset += (long)subregions[i].bSize;
            }

            var tileSlices = _tiles.AsSpan(0, tileCount);
            var header = BuildFrameHeader(context, *tiles, *postEncode, Av1Obu.TileSizeBytesFor(tileSlices));

            var output = _output.AsSpan();
            var length = Av1Obu.WriteTemporalDelimiter(output);
            if (context.KeyFrame)
                length += Av1Obu.WriteSequenceHeader(output[length..], _sequenceHeader);

            length += Av1Obu.WriteFrameHeader(output[length..], _sequenceHeader, header);

            var bitstreamBytes = metadata->EncodedBitstreamWrittenBytesCount;
            var bitstream = (byte*)D3D12Resources.Map(context.BitstreamPtr, bitstreamBytes);
            try
            {
                length += Av1Obu.WriteTileGroup(output[length..], new ReadOnlySpan<byte>(bitstream, (int)bitstreamBytes), tileSlices, header.TileSizeBytes);
            }
            finally
            {
                D3D12Resources.Unmap(context.BitstreamPtr, 0);
            }

            return length;
        }
        finally
        {
            D3D12Resources.Unmap(context.ResolvedMetadataPtr, 0);
        }
    }

    private Av1FrameHeader BuildFrameHeader(
        FrameContext context,
        in D3D12_VIDEO_ENCODER_AV1_PICTURE_CONTROL_SUBREGIONS_LAYOUT_DATA_TILES tiles,
        in D3D12_VIDEO_ENCODER_AV1_POST_ENCODE_VALUES postEncode,
        byte tileSizeBytes)
    {
        ref var pic = ref *context.Picture;
        var reported = _caps.PostEncodeValues;

        // Quantization, loop filter and CDEF always come from the readback: it holds the values the encode used, which
        // some drivers (Intel) choose under CBR without reporting the flags for them.

        var header = new Av1FrameHeader
        {
            FrameType = pic.FrameType,
            OrderHint = context.OrderHint,
            PrimaryRefFrame = Has(reported, D3D12_VIDEO_ENCODER_AV1_POST_ENCODE_VALUES_FLAGS.D3D12_VIDEO_ENCODER_AV1_POST_ENCODE_VALUES_FLAG_PRIMARY_REF_FRAME)
                ? (byte)postEncode.PrimaryRefFrame
                : (byte)pic.PrimaryRefFrame,
            RefreshFrameFlags = (byte)pic.RefreshFrameFlags,
            RefOrderHint = context.RefOrderHints,
            FrameWidth = _options.Width,
            FrameHeight = _options.Height,
            InterpolationFilter = pic.InterpolationFilter,
            UniformTileSpacing = _layoutMode != D3D12_VIDEO_ENCODER_FRAME_SUBREGION_LAYOUT_MODE.D3D12_VIDEO_ENCODER_FRAME_SUBREGION_LAYOUT_MODE_CONFIGURABLE_GRID_PARTITION,
            Tiles = tiles.RowCount == 0 ? _state->Tiles : tiles,
            TileSizeBytes = tileSizeBytes,
            Quantization = postEncode.Quantization,
            SegmentationEnabled = _autoSegmentation && postEncode.SegmentationConfig.NumSegments != 0,
            Segmentation = postEncode.SegmentationConfig,
            QuantizationDelta = Has(reported, D3D12_VIDEO_ENCODER_AV1_POST_ENCODE_VALUES_FLAGS.D3D12_VIDEO_ENCODER_AV1_POST_ENCODE_VALUES_FLAG_QUANTIZATION_DELTA)
                ? postEncode.QuantizationDelta
                : pic.QuantizationDelta,
            LoopFilter = postEncode.LoopFilter,
            LoopFilterDelta = Has(reported, D3D12_VIDEO_ENCODER_AV1_POST_ENCODE_VALUES_FLAGS.D3D12_VIDEO_ENCODER_AV1_POST_ENCODE_VALUES_FLAG_LOOP_FILTER_DELTA)
                ? postEncode.LoopFilterDelta
                : pic.LoopFilterDelta,
            Cdef = postEncode.CDEF,
            TxMode = pic.TxMode,
            ReferenceSelect = Has(reported, D3D12_VIDEO_ENCODER_AV1_POST_ENCODE_VALUES_FLAGS.D3D12_VIDEO_ENCODER_AV1_POST_ENCODE_VALUES_FLAG_COMPOUND_PREDICTION_MODE)
                ? postEncode.CompoundPredictionType != (ulong)D3D12_VIDEO_ENCODER_AV1_COMP_PREDICTION_TYPE.D3D12_VIDEO_ENCODER_AV1_COMP_PREDICTION_TYPE_SINGLE_REFERENCE
                : pic.CompoundPredictionType != D3D12_VIDEO_ENCODER_AV1_COMP_PREDICTION_TYPE.D3D12_VIDEO_ENCODER_AV1_COMP_PREDICTION_TYPE_SINGLE_REFERENCE,
        };

        var reportsIndices = Has(reported, D3D12_VIDEO_ENCODER_AV1_POST_ENCODE_VALUES_FLAGS.D3D12_VIDEO_ENCODER_AV1_POST_ENCODE_VALUES_FLAG_REFERENCE_INDICES);
        for (var i = 0; i < Av1Obu.RefsPerFrame; i++)
            header.RefFrameIdx[i] = (byte)(reportsIndices && !context.KeyFrame ? postEncode.ReferenceIndices[i] : pic.ReferenceIndices[i]);

        return header;
    }

    private static bool Has(D3D12_VIDEO_ENCODER_AV1_POST_ENCODE_VALUES_FLAGS flags, D3D12_VIDEO_ENCODER_AV1_POST_ENCODE_VALUES_FLAGS flag) => (flags & flag) != 0;

    private D3D12_VIDEO_ENCODER_SUPPORT_FLAGS CheckSupport()
    {
        D3D12_FEATURE_DATA_VIDEO_ENCODER_RESOLUTION_SUPPORT_LIMITS1 limits = default;
        var support = new D3D12_FEATURE_DATA_VIDEO_ENCODER_SUPPORT2
        {
            Codec = Codec,
            InputFormat = InputFormat,
            CodecConfiguration = CodecConfigDesc(),
            CodecGopSequence = GopDesc(),
            RateControl = RateControlDesc(),
            IntraRefresh = _options.IntraRefreshFrames > 0
                ? D3D12_VIDEO_ENCODER_INTRA_REFRESH_MODE.D3D12_VIDEO_ENCODER_INTRA_REFRESH_MODE_ROW_BASED
                : D3D12_VIDEO_ENCODER_INTRA_REFRESH_MODE.D3D12_VIDEO_ENCODER_INTRA_REFRESH_MODE_NONE,
            SubregionFrameEncoding = _layoutMode,
            ResolutionsListCount = 1,
            pResolutionList = (nint)(&_state->Resolution),
            MaxReferenceFramesInDPB = (uint)_options.ReferenceFrames,
            SuggestedProfile = ProfileDesc(),
            SuggestedLevel = SuggestedLevelDesc(),
            pResolutionDependentSupport = (nint)(&limits),
            SubregionFrameEncodingData = TilesDesc(),
        };

        // SuggestedProfile is an output; point it at scratch so the configured profile is not overwritten.
        var suggestedProfile = _state->Profile;
        support.SuggestedProfile.Anonymous.pAV1Profile = (nint)(&suggestedProfile);

        _videoDevice.CheckFeatureSupport(D3D12_FEATURE_VIDEO.D3D12_FEATURE_VIDEO_ENCODER_SUPPORT2, (nint)(&support), (uint)sizeof(D3D12_FEATURE_DATA_VIDEO_ENCODER_SUPPORT2)).ThrowOnError();
        if ((support.SupportFlags & D3D12_VIDEO_ENCODER_SUPPORT_FLAGS.D3D12_VIDEO_ENCODER_SUPPORT_FLAG_GENERAL_SUPPORT_OK) == 0)
        {
            // Drivers without VBV size control reject the rate control config; fall back to driver-chosen VBV sizes.
            if (_vbvEnabled && (support.ValidationFlags & D3D12_VIDEO_ENCODER_VALIDATION_FLAGS.D3D12_VIDEO_ENCODER_VALIDATION_FLAG_RATE_CONTROL_CONFIGURATION_NOT_SUPPORTED) != 0)
            {
                _vbvEnabled = false;
                return CheckSupport();
            }

            if (_options.MaxFrameSizeFrames > 0 && (support.SupportFlags & D3D12_VIDEO_ENCODER_SUPPORT_FLAGS.D3D12_VIDEO_ENCODER_SUPPORT_FLAG_RATE_CONTROL_MAX_FRAME_SIZE_AVAILABLE) == 0)
                throw new NotSupportedException("This encoder does not support a maximum frame size cap; bound frame sizes with the VBV instead.");

            throw new NotSupportedException($"AV1 encoder configuration rejected: {support.ValidationFlags}");
        }

        // Some drivers accept the row-based mode query yet report a maximum duration of 0, which rejects every wave.
        if (_options.IntraRefreshFrames > limits.MaxIntraRefreshFrameDuration)
            throw new NotSupportedException($"Intra refresh of {_options.IntraRefreshFrames} frames exceeds the encoder limit of {limits.MaxIntraRefreshFrameDuration} for this configuration.");

        _state->ResolutionLimits = limits;
        return support.SupportFlags;
    }

    private D3D12_FEATURE_DATA_VIDEO_ENCODER_RESOURCE_REQUIREMENTS QueryResourceRequirements()
    {
        var requirements = new D3D12_FEATURE_DATA_VIDEO_ENCODER_RESOURCE_REQUIREMENTS
        {
            Codec = Codec,
            Profile = ProfileDesc(),
            InputFormat = InputFormat,
            PictureTargetResolution = _state->Resolution,
        };
        _videoDevice.CheckFeatureSupport(D3D12_FEATURE_VIDEO.D3D12_FEATURE_VIDEO_ENCODER_RESOURCE_REQUIREMENTS, (nint)(&requirements), (uint)sizeof(D3D12_FEATURE_DATA_VIDEO_ENCODER_RESOURCE_REQUIREMENTS)).ThrowOnError();
        if (!requirements.IsSupported)
            throw new NotSupportedException("AV1 encoder resource requirements query rejected the configuration.");

        return requirements;
    }

    private void ConfigureTiles(Av1EncoderOptions options)
    {
        ref var tiles = ref _state->Tiles;
        tiles.ColCount = options.TileColumns;
        tiles.RowCount = options.TileRows;

        var sbCols = (options.Width + 63) / 64;
        var sbRows = (options.Height + 63) / 64;
        if (_layoutMode == D3D12_VIDEO_ENCODER_FRAME_SUBREGION_LAYOUT_MODE.D3D12_VIDEO_ENCODER_FRAME_SUBREGION_LAYOUT_MODE_FULL_FRAME)
        {
            tiles.ColWidths[0] = sbCols;
            tiles.RowHeights[0] = sbRows;
            return;
        }

        D3D12_VIDEO_ENCODER_AV1_FRAME_SUBREGION_LAYOUT_CONFIG_SUPPORT tileSupport = default;
        tileSupport.TilesConfiguration = tiles;
        var query = new D3D12_FEATURE_DATA_VIDEO_ENCODER_FRAME_SUBREGION_LAYOUT_CONFIG
        {
            Codec = Codec,
            Profile = ProfileDesc(),
            Level = LevelDesc(),
            SubregionMode = _layoutMode,
            FrameResolution = _state->Resolution,
        };
        query.CodecSupport.DataSize = (uint)sizeof(D3D12_VIDEO_ENCODER_AV1_FRAME_SUBREGION_LAYOUT_CONFIG_SUPPORT);
        query.CodecSupport.Anonymous.pAV1Support = (nint)(&tileSupport);

        _videoDevice.CheckFeatureSupport(D3D12_FEATURE_VIDEO.D3D12_FEATURE_VIDEO_ENCODER_FRAME_SUBREGION_LAYOUT_CONFIG, (nint)(&query), (uint)sizeof(D3D12_FEATURE_DATA_VIDEO_ENCODER_FRAME_SUBREGION_LAYOUT_CONFIG)).ThrowOnError();
        if (!query.IsSupported)
            throw new NotSupportedException($"{options.TileColumns}x{options.TileRows} AV1 tiles are not supported ({tileSupport.ValidationFlags}).");

        tiles = tileSupport.TilesConfiguration;
    }

    private IComObject<ID3D12Resource>[] CreateDpb(ID3D12Device device, Av1EncoderOptions options, D3D12_VIDEO_ENCODER_SUPPORT_FLAGS supportFlags)
    {
        const D3D12_RESOURCE_FLAGS flags = D3D12_RESOURCE_FLAGS.D3D12_RESOURCE_FLAG_VIDEO_ENCODE_REFERENCE_ONLY | D3D12_RESOURCE_FLAGS.D3D12_RESOURCE_FLAG_DENY_SHADER_RESOURCE;
        if ((supportFlags & D3D12_VIDEO_ENCODER_SUPPORT_FLAGS.D3D12_VIDEO_ENCODER_SUPPORT_FLAG_RECONSTRUCTED_FRAMES_REQUIRE_TEXTURE_ARRAYS) != 0)
        {
            var array = D3D12Resources.CreateTexture2D(device, options.Width, options.Height, InputFormat, (ushort)_dpb.Length, flags);
            var pointer = ComInterop.InterfacePointer(array);
            for (var i = 0; i < _dpb.Length; i++)
                _dpb[i] = new DpbTexture { Resource = pointer, Subresource = (uint)i, IsArraySlice = true };

            return [array];
        }

        var textures = new IComObject<ID3D12Resource>[_dpb.Length];
        for (var i = 0; i < _dpb.Length; i++)
        {
            textures[i] = D3D12Resources.CreateTexture2D(device, options.Width, options.Height, InputFormat, 1, flags);
            _dpb[i] = new DpbTexture { Resource = ComInterop.InterfacePointer(textures[i]) };
        }

        return textures;
    }

    private void SetRateControl(long bitrateBps)
    {
        var frameBits = bitrateBps / _options.FrameRate;
        _state->Cbr = new D3D12_VIDEO_ENCODER_RATE_CONTROL_CBR1
        {
            TargetBitRate = (ulong)bitrateBps,
            InitialQP = _options.InitialQp,
            MaxFrameBitSize = (ulong)(frameBits * _options.MaxFrameSizeFrames),
            VBVCapacity = (ulong)(frameBits * _options.VbvFrames),
            InitialVBVFullness = (ulong)(frameBits * _options.VbvFrames * _options.InitialVbvFullness),
            QualityVsSpeed = _options.QualityVsSpeed ?? 0,
        };
    }

    private D3D12_VIDEO_ENCODER_PROFILE_DESC ProfileDesc()
    {
        var desc = new D3D12_VIDEO_ENCODER_PROFILE_DESC { DataSize = (uint)sizeof(D3D12_VIDEO_ENCODER_AV1_PROFILE) };
        desc.Anonymous.pAV1Profile = (nint)(&_state->Profile);
        return desc;
    }

    private D3D12_VIDEO_ENCODER_LEVEL_SETTING LevelDesc()
    {
        var desc = new D3D12_VIDEO_ENCODER_LEVEL_SETTING { DataSize = (uint)sizeof(D3D12_VIDEO_ENCODER_AV1_LEVEL_TIER_CONSTRAINTS) };
        desc.Anonymous.pAV1LevelSetting = (nint)(&_state->Level);
        return desc;
    }

    private D3D12_VIDEO_ENCODER_LEVEL_SETTING SuggestedLevelDesc()
    {
        var desc = new D3D12_VIDEO_ENCODER_LEVEL_SETTING { DataSize = (uint)sizeof(D3D12_VIDEO_ENCODER_AV1_LEVEL_TIER_CONSTRAINTS) };
        desc.Anonymous.pAV1LevelSetting = (nint)(&_state->SuggestedLevel);
        return desc;
    }

    private D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION CodecConfigDesc()
    {
        var desc = new D3D12_VIDEO_ENCODER_CODEC_CONFIGURATION { DataSize = (uint)sizeof(D3D12_VIDEO_ENCODER_AV1_CODEC_CONFIGURATION) };
        desc.Anonymous.pAV1Config = (nint)(&_state->CodecConfig);
        return desc;
    }

    private D3D12_VIDEO_ENCODER_SEQUENCE_GOP_STRUCTURE GopDesc()
    {
        var desc = new D3D12_VIDEO_ENCODER_SEQUENCE_GOP_STRUCTURE { DataSize = (uint)sizeof(D3D12_VIDEO_ENCODER_AV1_SEQUENCE_STRUCTURE) };
        desc.Anonymous.pAV1SequenceStructure = (nint)(&_state->Gop);
        return desc;
    }

    /// <summary>
    /// CBR, or constant QP under <see cref="Av1RateControl.PerFrameQp"/>. A speed setting needs the extension structs;
    /// without it the base structs are passed, which are the extension structs less their last field.
    /// </summary>
    private D3D12_VIDEO_ENCODER_RATE_CONTROL RateControlDesc()
    {
        var flags = D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAGS.D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAG_NONE;
        var extended = _options.QualityVsSpeed.HasValue;
        if (extended)
            flags |= D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAGS.D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAG_ENABLE_EXTENSION1_SUPPORT | D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAGS.D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAG_ENABLE_QUALITY_VS_SPEED;

        var desc = new D3D12_VIDEO_ENCODER_RATE_CONTROL
        {
            TargetFrameRate = new DXGI_RATIONAL { Numerator = _options.FrameRateNumerator, Denominator = _options.FrameRateDenominator },
        };

        if (_qp is not null)
        {
            desc.Mode = D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE.D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_CQP;
            desc.Flags = flags;
            desc.ConfigParams.DataSize = (uint)(extended ? sizeof(D3D12_VIDEO_ENCODER_RATE_CONTROL_CQP1) : sizeof(D3D12_VIDEO_ENCODER_RATE_CONTROL_CQP));
            desc.ConfigParams.Anonymous.pConfiguration_CQP1 = (nint)(&_state->Cqp);
            return desc;
        }

        if (_vbvEnabled)
            flags |= D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAGS.D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAG_ENABLE_VBV_SIZES;

        if (_options.MaxFrameSizeFrames > 0)
            flags |= D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAGS.D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAG_ENABLE_MAX_FRAME_SIZE;

        if (_options.InitialQp > 0)
            flags |= D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAGS.D3D12_VIDEO_ENCODER_RATE_CONTROL_FLAG_ENABLE_INITIAL_QP;

        desc.Mode = D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE.D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_CBR;
        desc.Flags = flags;
        desc.ConfigParams.DataSize = (uint)(extended ? sizeof(D3D12_VIDEO_ENCODER_RATE_CONTROL_CBR1) : sizeof(D3D12_VIDEO_ENCODER_RATE_CONTROL_CBR));
        desc.ConfigParams.Anonymous.pConfiguration_CBR1 = (nint)(&_state->Cbr);
        return desc;
    }

    private D3D12_VIDEO_ENCODER_PICTURE_CONTROL_SUBREGIONS_LAYOUT_DATA TilesDesc()
    {
        var desc = new D3D12_VIDEO_ENCODER_PICTURE_CONTROL_SUBREGIONS_LAYOUT_DATA { DataSize = (uint)sizeof(D3D12_VIDEO_ENCODER_AV1_PICTURE_CONTROL_SUBREGIONS_LAYOUT_DATA_TILES) };
        desc.Anonymous.pTilesPartition_AV1 = (nint)(&_state->Tiles);
        return desc;
    }

    private static D3D12_VIDEO_ENCODER_PICTURE_CONTROL_CODEC_DATA PictureDesc(FrameContext context)
    {
        var desc = new D3D12_VIDEO_ENCODER_PICTURE_CONTROL_CODEC_DATA { DataSize = (uint)sizeof(D3D12_VIDEO_ENCODER_AV1_PICTURE_CONTROL_CODEC_DATA) };
        desc.Anonymous.pAV1PicData = (nint)context.Picture;
        return desc;
    }

    private static D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAGS SelectFeatures(Av1EncoderCapabilities caps)
    {
        const D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAGS wanted =
            D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAGS.D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAG_ORDER_HINT_TOOLS |
            D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAGS.D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAG_CDEF_FILTERING |
            D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAGS.D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAG_QUANTIZATION_DELTAS;

        var flags = caps.RequiredFeatures | (caps.SupportedFeatures & wanted);
        if ((flags & caps.SupportedFeatures) != flags)
            throw new NotSupportedException($"Required AV1 tools are not all supported: {flags & ~caps.SupportedFeatures}");

        return flags;
    }

    private static Av1SequenceHeader BuildSequenceHeader(Av1EncoderOptions options, D3D12_VIDEO_ENCODER_AV1_LEVEL_TIER_CONSTRAINTS level, D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAGS features)
    {
        bool Uses(D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAGS flag) => (features & flag) != 0;

        return new Av1SequenceHeader
        {
            MaxFrameWidth = options.Width,
            MaxFrameHeight = options.Height,
            SeqLevelIdx = (byte)level.Level,
            SeqTierHigh = level.Tier == D3D12_VIDEO_ENCODER_AV1_TIER.D3D12_VIDEO_ENCODER_AV1_TIER_HIGH,
            Use128x128Superblock = Uses(D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAGS.D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAG_128x128_SUPERBLOCK),
            EnableFilterIntra = Uses(D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAGS.D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAG_FILTER_INTRA),
            EnableIntraEdgeFilter = Uses(D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAGS.D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAG_INTRA_EDGE_FILTER),
            EnableInterintraCompound = Uses(D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAGS.D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAG_INTERINTRA_COMPOUND),
            EnableMaskedCompound = Uses(D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAGS.D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAG_MASKED_COMPOUND),
            EnableWarpedMotion = Uses(D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAGS.D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAG_WARPED_MOTION),
            EnableDualFilter = Uses(D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAGS.D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAG_DUAL_FILTER),
            EnableOrderHint = Uses(D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAGS.D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAG_ORDER_HINT_TOOLS),
            EnableJntComp = Uses(D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAGS.D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAG_JNT_COMP),
            EnableRefFrameMvs = Uses(D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAGS.D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAG_FRAME_REFERENCE_MOTION_VECTORS),
            OrderHintBits = OrderHintBits,
            EnableSuperres = Uses(D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAGS.D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAG_SUPER_RESOLUTION),
            EnableCdef = Uses(D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAGS.D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAG_CDEF_FILTERING),
            EnableRestoration = Uses(D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAGS.D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAG_LOOP_RESTORATION_FILTER),
            ColorDescriptionPresent = true,
            ColorPrimaries = 1,          // BT.709
            TransferCharacteristics = 1, // BT.709
            MatrixCoefficients = 1,      // BT.709
            SeparateUvDeltaQ = true,
        };
    }

    private static D3D12_VIDEO_ENCODER_AV1_INTERPOLATION_FILTERS SelectInterpolationFilter(D3D12_VIDEO_ENCODER_AV1_INTERPOLATION_FILTERS_FLAGS supported)
    {
        // Flag bit n corresponds to filter value n; prefer per-block switchable filters, otherwise the lowest supported.
        if ((supported & D3D12_VIDEO_ENCODER_AV1_INTERPOLATION_FILTERS_FLAGS.D3D12_VIDEO_ENCODER_AV1_INTERPOLATION_FILTERS_FLAG_SWITCHABLE) != 0)
            return D3D12_VIDEO_ENCODER_AV1_INTERPOLATION_FILTERS.D3D12_VIDEO_ENCODER_AV1_INTERPOLATION_FILTERS_SWITCHABLE;

        for (var i = 0; i <= (int)D3D12_VIDEO_ENCODER_AV1_INTERPOLATION_FILTERS.D3D12_VIDEO_ENCODER_AV1_INTERPOLATION_FILTERS_SWITCHABLE; i++)
        {
            if (((int)supported & (1 << i)) != 0)
                return (D3D12_VIDEO_ENCODER_AV1_INTERPOLATION_FILTERS)i;
        }

        return D3D12_VIDEO_ENCODER_AV1_INTERPOLATION_FILTERS.D3D12_VIDEO_ENCODER_AV1_INTERPOLATION_FILTERS_EIGHTTAP;
    }

    private static D3D12_VIDEO_ENCODER_AV1_TX_MODE SelectTxMode(D3D12_VIDEO_ENCODER_AV1_TX_MODE_FLAGS supported)
    {
        if ((supported & D3D12_VIDEO_ENCODER_AV1_TX_MODE_FLAGS.D3D12_VIDEO_ENCODER_AV1_TX_MODE_FLAG_SELECT) != 0)
            return D3D12_VIDEO_ENCODER_AV1_TX_MODE.D3D12_VIDEO_ENCODER_AV1_TX_MODE_SELECT;

        return (supported & D3D12_VIDEO_ENCODER_AV1_TX_MODE_FLAGS.D3D12_VIDEO_ENCODER_AV1_TX_MODE_FLAG_LARGEST) != 0
            ? D3D12_VIDEO_ENCODER_AV1_TX_MODE.D3D12_VIDEO_ENCODER_AV1_TX_MODE_LARGEST
            : D3D12_VIDEO_ENCODER_AV1_TX_MODE.D3D12_VIDEO_ENCODER_AV1_TX_MODE_ONLY4x4;
    }

    private static ulong AlignUp(ulong value, uint alignment) => (value + alignment - 1) / alignment * alignment;

    public void Dispose()
    {
        _queue?.WaitIdle();
        if (_contexts is not null)
        {
            foreach (var context in _contexts)
                context?.Dispose();
        }

        _commandList?.Dispose();
        _queue?.Dispose();
        _heap?.Dispose();
        _encoder?.Dispose();
        if (_dpbResources is not null)
        {
            foreach (var resource in _dpbResources)
                resource.Dispose();
        }

        if (_state is not null)
            NativeMemory.Free(_state);
    }

    private struct DpbTexture
    {
        public nint Resource;
        public uint Subresource;
        public bool IsArraySlice;
    }

    /// <summary>What one AV1 reference slot holds; Texture indexes the DPB textures, -1 before the first key frame.</summary>
    private struct RefSlot
    {
        public long FrameNumber;
        public int Texture;
        public uint OrderHint;
        public uint PictureIndex;
        public D3D12_VIDEO_ENCODER_AV1_FRAME_TYPE FrameType;
    }

    /// <summary>Descriptors referenced by pointer from the D3D12 argument structs; allocated once so they never move.</summary>
    private unsafe struct NativeState
    {
        public D3D12_VIDEO_ENCODER_AV1_PROFILE Profile;
        public D3D12_VIDEO_ENCODER_AV1_LEVEL_TIER_CONSTRAINTS Level;
        public D3D12_VIDEO_ENCODER_AV1_LEVEL_TIER_CONSTRAINTS SuggestedLevel;
        public D3D12_VIDEO_ENCODER_AV1_CODEC_CONFIGURATION CodecConfig;
        public D3D12_VIDEO_ENCODER_AV1_SEQUENCE_STRUCTURE Gop;
        public D3D12_VIDEO_ENCODER_RATE_CONTROL_CBR1 Cbr;
        public D3D12_VIDEO_ENCODER_RATE_CONTROL_CQP1 Cqp;
        public D3D12_VIDEO_ENCODER_PICTURE_RESOLUTION_DESC Resolution;
        public D3D12_VIDEO_ENCODER_AV1_PICTURE_CONTROL_SUBREGIONS_LAYOUT_DATA_TILES Tiles;
        public D3D12_FEATURE_DATA_VIDEO_ENCODER_RESOLUTION_SUPPORT_LIMITS1 ResolutionLimits;
        public fixed long ReferenceTextures[Av1Obu.NumRefFrames];
        public fixed uint ReferenceSubresources[Av1Obu.NumRefFrames];
    }

    /// <summary>
    /// One pipeline slot: the command allocator and buffers a frame uses, and the picture control and state its
    /// headers are written from once it completes. Interface pointers are cached for allocation-free calls.
    /// </summary>
    private sealed class FrameContext : IDisposable
    {
        private readonly IComObject<ID3D12CommandAllocator>? _allocator;
        private readonly IComObject<ID3D12Resource>? _bitstream;
        private readonly IComObject<ID3D12Resource>? _opaqueMetadata;
        private readonly IComObject<ID3D12Resource>? _resolvedMetadata;

        public FrameContext(ID3D12Device device, ulong bitstreamCapacity, ulong opaqueMetadataSize, ulong resolvedMetadataSize)
        {
            try
            {
                Picture = (D3D12_VIDEO_ENCODER_AV1_PICTURE_CONTROL_CODEC_DATA*)NativeMemory.AllocZeroed((nuint)sizeof(D3D12_VIDEO_ENCODER_AV1_PICTURE_CONTROL_CODEC_DATA));

                device.CreateCommandAllocator(VideoEncode, typeof(ID3D12CommandAllocator).GUID, out var allocatorPtr).ThrowOnError();
                _allocator = ComInterop.Wrap<ID3D12CommandAllocator>(allocatorPtr);
                _bitstream = D3D12Resources.CreateBuffer(device, bitstreamCapacity, D3D12_HEAP_TYPE.D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_COPY_DEST);
                _opaqueMetadata = D3D12Resources.CreateBuffer(device, opaqueMetadataSize, D3D12_HEAP_TYPE.D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_COMMON);
                _resolvedMetadata = D3D12Resources.CreateBuffer(device, resolvedMetadataSize, D3D12_HEAP_TYPE.D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_STATES.D3D12_RESOURCE_STATE_COPY_DEST);

                AllocatorPtr = ComInterop.InterfacePointer(_allocator);
                BitstreamPtr = ComInterop.InterfacePointer(_bitstream);
                OpaqueMetadataPtr = ComInterop.InterfacePointer(_opaqueMetadata);
                ResolvedMetadataPtr = ComInterop.InterfacePointer(_resolvedMetadata);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public IComObject<ID3D12CommandAllocator> Allocator => _allocator!;

        public nint AllocatorPtr { get; }

        public nint BitstreamPtr { get; }

        public nint OpaqueMetadataPtr { get; }

        public nint ResolvedMetadataPtr { get; }

        /// <summary>Picture control the frame was encoded with; native so the encode arguments can point at it.</summary>
        public D3D12_VIDEO_ENCODER_AV1_PICTURE_CONTROL_CODEC_DATA* Picture { get; }

        public ulong FenceValue;
        public long FrameNumber;
        public long ReferenceFrame;
        public bool KeyFrame;
        public uint OrderHint;
        public long SubmittedTicks;
        public Av1RefOrderHints RefOrderHints;

        public void Dispose()
        {
            _allocator?.Dispose();
            _bitstream?.Dispose();
            _opaqueMetadata?.Dispose();
            _resolvedMetadata?.Dispose();
            if (Picture is not null)
                NativeMemory.Free(Picture);
        }
    }
}
