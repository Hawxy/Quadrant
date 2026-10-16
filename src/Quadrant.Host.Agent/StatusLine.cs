using System.Diagnostics;
using System.Globalization;

namespace Quadrant.Host.Agent;

/// <summary>Encoder options shared by the run and serve commands.</summary>
internal sealed class EncoderOptions
{
    public const string Usage = "--fps N --pipeline N --tiles CxR";

    public uint Fps { get; set; }

    public int Pipeline { get; set; } = 2;

    public uint TileColumns { get; set; } = 1;

    public uint TileRows { get; set; } = 1;

    public bool TryParse(string name, string value)
    {
        var inv = CultureInfo.InvariantCulture;
        switch (name)
        {
            case "--fps": Fps = uint.Parse(value, inv); return true;
            case "--pipeline": Pipeline = int.Parse(value, inv); return true;
            case "--tiles":
                var tiles = value.Split('x');
                TileColumns = uint.Parse(tiles[0], inv);
                TileRows = uint.Parse(tiles[1], inv);
                return true;
            default:
                return false;
        }
    }

    public StreamSettings Settings(long bitrateBps) => new()
    {
        BitrateBps = bitrateBps,
        FrameRate = Fps,
        PipelineDepth = Pipeline,
        TileColumns = TileColumns,
        TileRows = TileRows,
    };
}

/// <summary>Bytes a pipeline's threads allocated since the previous status line.</summary>
internal sealed class AllocationTracker
{
    private long _captureAtLastLine;

    public void Reset() => _captureAtLastLine = 0;

    public long Take(StreamPipeline pipeline, in StreamMonitor.Published latest)
    {
        var capture = pipeline.CaptureThreadAllocatedBytes;
        var allocated = capture - _captureAtLastLine + latest.OutputAllocated;
        _captureAtLastLine = capture;
        return allocated;
    }
}

internal static class StatusLine
{
    /// <summary>A stream's totals for its final line.</summary>
    public static string Total(StreamMonitor metrics)
    {
        var total = metrics.Total.Summarize();
        return $"{total.Frames} frames in {total.Seconds:F1} s, {total}";
    }

    /// <summary>The once-a-second line for a stream: its latest summary, or why there is none.</summary>
    public static string Format(StreamPipeline pipeline, in StreamMonitor.Published latest, AllocationTracker allocations)
    {
        var allocated = allocations.Take(pipeline, latest);
        if (latest.Timestamp == 0)
            return "starting";

        return Stopwatch.GetElapsedTime(latest.Timestamp) < TimeSpan.FromSeconds(1.5)
            ? $"{latest.Summary}  alloc {allocated} B"
            : $"idle: nothing on the monitor changed ({pipeline.UnchangedImages} unchanged presents skipped so far)";
    }
}
