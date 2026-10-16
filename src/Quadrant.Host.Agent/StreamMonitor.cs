using System.Diagnostics;
using Quadrant.Codec.Av1;
using Quadrant.Host;

namespace Quadrant.Host.Agent;

/// <summary>
/// The agent's sink for one stream: records per-second metrics on the output thread and publishes a summary for the
/// console, plus whole-run totals, and optionally writes the stream to an IVF file.
/// </summary>
internal sealed class StreamMonitor : IStreamSink, IDisposable
{
    private readonly StreamMetrics _window = new();
    private readonly Lock _lock = new();
    private IvfWriter? _ivf;
    private long _windowStart;
    private long _outputAllocatedAtWindow;
    private Published _latest;

    /// <summary>Writes the stream to an IVF file from the first frame on; call before the stream starts.</summary>
    public void WriteTo(string path, StreamPipeline pipeline) =>
        _ivf = new IvfWriter(File.Create(path), (ushort)pipeline.Width, (ushort)pipeline.Height, 1, pipeline.FrameRate);

    /// <summary>Metrics for the whole run; read them only after the stream has stopped.</summary>
    public StreamMetrics Total { get; } = new();

    /// <summary>The latest one-second summary, the time it was published and the output thread's allocations during that second.</summary>
    public Published Latest
    {
        get
        {
            lock (_lock)
                return _latest;
        }
    }

    public void OnFrame(in StreamFrame frame, ReadOnlySpan<byte> temporalUnit)
    {
        if (_windowStart == 0)
        {
            _windowStart = frame.OutputTimestamp;
            _outputAllocatedAtWindow = GC.GetAllocatedBytesForCurrentThread();
        }

        _window.Record(frame);
        Total.Record(frame);
        _ivf?.WriteFrame(temporalUnit, (ulong)frame.Index);

        var elapsed = frame.OutputTimestamp - _windowStart;
        if (elapsed < Stopwatch.Frequency)
            return;

        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var published = new Published(_window.Summarize((double)elapsed / Stopwatch.Frequency), frame.OutputTimestamp, allocated - _outputAllocatedAtWindow);
        lock (_lock)
            _latest = published;

        _window.Reset();
        _windowStart = frame.OutputTimestamp;
        _outputAllocatedAtWindow = allocated;
    }

    public void Dispose() => _ivf?.Dispose();

    public readonly record struct Published(StreamSummary Summary, long Timestamp, long OutputAllocated);
}
