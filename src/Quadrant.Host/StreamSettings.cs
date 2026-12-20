namespace Quadrant.Host;

/// <summary>Encoder and pacing settings for one monitor's stream.</summary>
public sealed record StreamSettings
{
    public required long BitrateBps { get; init; }

    /// <summary>Frame rate the rate control budgets for; 0 uses the monitor's refresh rate.</summary>
    public uint FrameRate { get; init; }

    /// <summary>Frames in flight between capture and output (1..4).</summary>
    public int PipelineDepth { get; init; } = 2;

    public uint TileColumns { get; init; } = 1;

    public uint TileRows { get; init; } = 1;

    public double VbvFrames { get; init; } = 16;

    /// <summary>
    /// Recent frames kept as references (2..7). A recovery can predict from any of them; an older last good frame
    /// costs a key frame. At high frame rates a loss report arrives several frames after the last good one.
    /// </summary>
    public int ReferenceFrames { get; init; } = 7;

    /// <summary>Rate control, or null to choose by GPU: per-frame QP on Intel, the driver's CBR elsewhere.</summary>
    public Av1RateControl? RateControl { get; init; }

    /// <summary>
    /// The driver's encode speed setting, or null to choose by GPU: the fastest (0) on Intel and NVIDIA, the driver
    /// default elsewhere. On NVIDIA, 0 encodes 3440x1440 about 0.5 ms faster than the default at the same PSNR.
    /// </summary>
    public uint? QualityVsSpeed { get; init; }

    /// <summary>The stream stops by itself after this many frames; 0 runs until <see cref="StreamPipeline.Stop"/>.</summary>
    public long MaxFrames { get; init; }
}

/// <summary>One encoded temporal unit with the timings of its trip through the pipeline (Stopwatch timestamps and ticks).</summary>
/// <param name="Index">Frame number within the stream, from 0.</param>
/// <param name="ReferenceFrame">The frame this one predicts from, or -1 for a key frame.</param>
/// <param name="PresentTimestamp">When the desktop image was presented (DXGI LastPresentTime); for a repeated image, when it was resubmitted.</param>
/// <param name="AcquiredTimestamp">When DDA handed the image over.</param>
/// <param name="OutputTimestamp">When the temporal unit was assembled.</param>
/// <param name="ConvertTicks">GPU time of the BGRA to NV12 conversion, or -1 if not available.</param>
/// <param name="EncodeTicks">Submission to completed encode, including time queued behind earlier frames.</param>
/// <param name="MissedPresents">Presents folded into this image since the previous one.</param>
/// <param name="InputTexture">The NV12 texture the frame was encoded from (an ID3D12Resource pointer), valid during the callback.</param>
public readonly record struct StreamFrame(
    long Index,
    bool IsKeyFrame,
    long ReferenceFrame,
    int Length,
    long PresentTimestamp,
    long AcquiredTimestamp,
    long OutputTimestamp,
    long ConvertTicks,
    long EncodeTicks,
    long AssembleTicks,
    uint MissedPresents,
    nint InputTexture);

/// <summary>Receives a stream's encoded frames.</summary>
public interface IStreamSink
{
    /// <summary>
    /// Called on the stream's output thread for every temporal unit, in order. The span is only valid during the call,
    /// and the next frame waits until the call returns, so hand the data off quickly and do not allocate.
    /// </summary>
    void OnFrame(in StreamFrame frame, ReadOnlySpan<byte> temporalUnit);
}
