using DirectN;
using DirectN.Extensions.Com;
using Quadrant.Codec.Av1;
using Quadrant.Gpu;
using Quadrant.Interop;

namespace Quadrant.EncoderHarness;

/// <summary>An encoder backend with its own copy of the synthetic input frames on the GPU.</summary>
internal interface IHarnessEncoder : IDisposable
{
    string Description { get; }

    /// <summary>The temporal unit of the last collected frame.</summary>
    ReadOnlySpan<byte> EncodedData { get; }

    /// <summary>Frames that can be submitted before one must be collected.</summary>
    int PipelineDepth { get; }

    /// <summary>Starts encoding input frame <paramref name="input"/> and returns its frame number.</summary>
    long Submit(int input, bool forceKeyFrame);

    /// <summary>Waits for the oldest submitted frame until a Stopwatch timestamp; true when <see cref="Collect"/> would not block.</summary>
    bool WaitForOutput(long deadline);

    /// <summary>Returns the oldest submitted frame, waiting for it if needed.</summary>
    Av1EncodedFrame Collect();

    /// <summary>Predict the next frame from an older one; false when the backend cannot.</summary>
    bool RecoverFrom(long frameNumber);

    /// <summary>Anything unusual the backend observed during the run.</summary>
    string? RunNotes => null;
}

internal readonly record struct SourceFrame(byte[] Luma, byte[] Chroma);

internal sealed class D3D12HarnessEncoder : IHarnessEncoder
{
    private readonly IComObject<ID3D12Resource>[] _inputs;
    private readonly nint[] _inputPointers;
    private readonly D3D12Av1Encoder _encoder;

    public D3D12HarnessEncoder(ID3D12Device device, Av1EncoderOptions options, IReadOnlyList<SourceFrame> frames)
    {
        _inputs = new IComObject<ID3D12Resource>[frames.Count];
        _inputPointers = new nint[frames.Count];
        using (var uploader = new Nv12Uploader(device, options.Width, options.Height))
        {
            for (var i = 0; i < frames.Count; i++)
            {
                _inputs[i] = uploader.CreateTexture(frames[i].Luma, frames[i].Chroma);
                _inputPointers[i] = ComInterop.InterfacePointer(_inputs[i]);
            }
        }

        _encoder = new D3D12Av1Encoder(device, options);

        var level = _encoder.Level;
        var flags = _encoder.SupportFlags;
        Description =
            $"D3D12 Video Encode, AV1 Main level {2 + ((int)level.Level / 4)}.{(int)level.Level % 4} " +
            $"{(level.Tier == D3D12_VIDEO_ENCODER_AV1_TIER.D3D12_VIDEO_ENCODER_AV1_TIER_HIGH ? "High" : "Main")}, " +
            $"{options.TileColumns}x{options.TileRows} tiles, VBV {(_encoder.VbvSizesApplied ? $"{options.VbvFrames} frame(s)" : "driver default")}, " +
            $"max frame {(options.MaxFrameSizeFrames > 0 ? $"{options.MaxFrameSizeFrames} frame(s)" : "off")}, " +
            $"intra refresh {(options.IntraRefreshFrames > 0 ? $"{options.IntraRefreshFrames} frames" : "off")}, {options.ReferenceFrames} reference frames, " +
            $"pipeline depth {options.PipelineDepth}\n" +
            $"Subregion notifications: {Has(flags, D3D12_VIDEO_ENCODER_SUPPORT_FLAGS.D3D12_VIDEO_ENCODER_SUPPORT_FLAG_SUBREGION_NOTIFICATION_ARRAY_OF_BUFFERS_AVAILABLE)}, " +
            $"texture-array DPB: {Has(flags, D3D12_VIDEO_ENCODER_SUPPORT_FLAGS.D3D12_VIDEO_ENCODER_SUPPORT_FLAG_RECONSTRUCTED_FRAMES_REQUIRE_TEXTURE_ARRAYS)}";
    }

    public string Description { get; }

    public ReadOnlySpan<byte> EncodedData => _encoder.EncodedData;

    public int PipelineDepth => _encoder.PipelineDepth;

    public long Submit(int input, bool forceKeyFrame) => _encoder.Submit(_inputPointers[input], forceKeyFrame);

    public bool WaitForOutput(long deadline) => _encoder.WaitForOutput(deadline);

    public Av1EncodedFrame Collect() => _encoder.Collect();

    public bool RecoverFrom(long frameNumber) => _encoder.RecoverFrom(frameNumber);

    private static bool Has(D3D12_VIDEO_ENCODER_SUPPORT_FLAGS flags, D3D12_VIDEO_ENCODER_SUPPORT_FLAGS flag) => (flags & flag) != 0;

    public void Dispose()
    {
        _encoder.Dispose();
        foreach (var input in _inputs)
            input.Dispose();
    }
}

internal sealed class MfHarnessEncoder : IHarnessEncoder
{
    private readonly IComObject<ID3D11Texture2D>[] _inputs;
    private readonly MfAv1Encoder _encoder;
    private readonly string _recovery;
    private readonly uint _refreshFrames;
    private Av1EncodedFrame? _pending;

    /// <param name="recovery">How a reported loss is repaired: "keyframe", "ltr" or "gir" (gradual intra refresh).</param>
    public MfHarnessEncoder(ID3D11Device device, Av1EncoderOptions options, IReadOnlyList<SourceFrame> frames, uint vendorId, string recovery, uint refreshFrames)
    {
        _recovery = recovery;
        _refreshFrames = refreshFrames;
        _inputs = new IComObject<ID3D11Texture2D>[frames.Count];
        for (var i = 0; i < frames.Count; i++)
            _inputs[i] = D3D11Device.CreateNv12Texture(device, options.Width, options.Height, frames[i].Luma, frames[i].Chroma);

        _encoder = new MfAv1Encoder(device, options, vendorId);
        Description =
            $"Media Foundation transform \"{_encoder.Name}\", VBV {options.VbvFrames} frame(s), loss recovery {recovery}" +
            (options.LtrFrames > 0 ? $" ({options.LtrFrames} LTR slots, mark every {options.LtrMarkInterval} frames)" : "") +
            (options.IntraRefreshFrames > 0 ? $", continuous intra refresh {options.IntraRefreshFrames}" : "") + "\n" +
            $"ICodecAPI supported: {string.Join(", ", _encoder.SupportedControls)}\n" +
            $"Rejected settings: {(_encoder.RejectedSettings.Count == 0 ? "none" : string.Join(", ", _encoder.RejectedSettings))}";
    }

    public string Description { get; }

    public ReadOnlySpan<byte> EncodedData => _encoder.EncodedData;

    // The transform is driven one frame at a time: Submit encodes and Collect hands the result over.
    public int PipelineDepth => 1;

    public long Submit(int input, bool forceKeyFrame)
    {
        if (_pending is not null)
            throw new InvalidOperationException("Collect the previous frame first.");

        _pending = _encoder.Encode(_inputs[input].Object, forceKeyFrame);
        return _pending.Value.FrameNumber;
    }

    public bool WaitForOutput(long deadline) => _pending is not null;

    public Av1EncodedFrame Collect()
    {
        var frame = _pending ?? throw new InvalidOperationException("No frame was submitted.");
        _pending = null;
        return frame;
    }

    public bool RecoverFrom(long frameNumber)
    {
        switch (_recovery)
        {
            case "ltr":
                return _encoder.RecoverFromLtr(frameNumber);
            case "gir":
                _encoder.RequestIntraRefresh(_refreshFrames);
                return true;
            default:
                return false;
        }
    }

    public string? RunNotes
    {
        get
        {
            var notes = new List<string>();
            if (_encoder.UnmatchedOutputs.Count > 0)
                notes.Add("Unmatched MF outputs:" + Environment.NewLine + "  " + string.Join(Environment.NewLine + "  ", _encoder.UnmatchedOutputs));

            if (_encoder.LtrEvents.Count > 0)
                notes.Add("LTR:" + Environment.NewLine + "  " + string.Join(Environment.NewLine + "  ", _encoder.LtrEvents));

            if (_encoder.RejectedSettings.Count > 0)
                notes.Add("Rejected settings: " + string.Join(", ", _encoder.RejectedSettings));

            return notes.Count == 0 ? null : string.Join(Environment.NewLine, notes);
        }
    }

    public void Dispose()
    {
        _encoder.Dispose();
        foreach (var input in _inputs)
            input.Dispose();
    }
}
