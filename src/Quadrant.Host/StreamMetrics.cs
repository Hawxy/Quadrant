using System.Diagnostics;

namespace Quadrant.Host;

/// <summary>Accumulates a stream's per-frame timings and sizes. Recording does not allocate; one thread records.</summary>
public sealed class StreamMetrics
{
    public LatencyHistogram PresentToAcquire { get; } = new();

    public LatencyHistogram Convert { get; } = new();

    public LatencyHistogram Encode { get; } = new();

    public LatencyHistogram Assemble { get; } = new();

    public LatencyHistogram CaptureToOutput { get; } = new();

    public long Frames { get; private set; }

    public long Bytes { get; private set; }

    public long KeyFrames { get; private set; }

    public long MissedPresents { get; private set; }

    public long MaxFrameBytes { get; private set; }

    /// <summary>Present timestamp of the first frame recorded since the last reset.</summary>
    public long FirstPresent { get; private set; }

    /// <summary>Output timestamp of the latest frame recorded.</summary>
    public long LastOutput { get; private set; }

    public void Record(in StreamFrame frame)
    {
        if (Frames == 0)
            FirstPresent = frame.PresentTimestamp;

        Frames++;
        Bytes += frame.Length;
        MaxFrameBytes = Math.Max(MaxFrameBytes, frame.Length);
        MissedPresents += frame.MissedPresents;
        if (frame.IsKeyFrame)
            KeyFrames++;

        PresentToAcquire.RecordTicks(frame.AcquiredTimestamp - frame.PresentTimestamp);
        if (frame.ConvertTicks >= 0)
            Convert.RecordTicks(frame.ConvertTicks);

        Encode.RecordTicks(frame.EncodeTicks);
        Assemble.RecordTicks(frame.AssembleTicks);
        CaptureToOutput.RecordTicks(frame.OutputTimestamp - frame.PresentTimestamp);
        LastOutput = frame.OutputTimestamp;
    }

    public void Reset()
    {
        PresentToAcquire.Reset();
        Convert.Reset();
        Encode.Reset();
        Assemble.Reset();
        CaptureToOutput.Reset();
        Frames = Bytes = KeyFrames = MissedPresents = MaxFrameBytes = 0;
        FirstPresent = LastOutput = 0;
    }

    /// <param name="seconds">Duration the rates are computed over; 0 uses first present to last output.</param>
    public StreamSummary Summarize(double seconds = 0)
    {
        if (seconds <= 0)
            seconds = Frames == 0 ? 0 : (double)(LastOutput - FirstPresent) / Stopwatch.Frequency;

        return new StreamSummary(
            Frames,
            seconds,
            seconds > 0 ? Frames / seconds : 0,
            seconds > 0 ? Bytes * 8 / seconds / 1_000_000 : 0,
            KeyFrames,
            MissedPresents,
            MaxFrameBytes,
            CaptureToOutput.PercentileMicroseconds(50),
            CaptureToOutput.PercentileMicroseconds(99),
            CaptureToOutput.MaxObservedMicroseconds,
            Encode.PercentileMicroseconds(50),
            Encode.PercentileMicroseconds(99),
            Convert.PercentileMicroseconds(50),
            PresentToAcquire.PercentileMicroseconds(99));
    }
}

/// <summary>A snapshot of <see cref="StreamMetrics"/>; latencies in microseconds.</summary>
public readonly record struct StreamSummary(
    long Frames,
    double Seconds,
    double FramesPerSecond,
    double Mbps,
    long KeyFrames,
    long MissedPresents,
    long MaxFrameBytes,
    long CaptureToOutputP50,
    long CaptureToOutputP99,
    long CaptureToOutputMax,
    long EncodeP50,
    long EncodeP99,
    long ConvertP50,
    long PresentToAcquireP99)
{
    public override string ToString() =>
        $"{FramesPerSecond,4:F0} fps {Mbps,6:F1} Mbps  capture-to-output p50 {CaptureToOutputP50 / 1000.0:F1} p99 {CaptureToOutputP99 / 1000.0:F1} ms  " +
        $"encode p50 {EncodeP50 / 1000.0:F1} ms  convert {ConvertP50} us  key {KeyFrames}  missed {MissedPresents}";
}
