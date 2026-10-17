using System.Diagnostics;
using DirectN;
using Quadrant.Codec.Av1;
using Quadrant.Core.Metrics;
using Quadrant.Gpu;
using Quadrant.Host;

namespace Quadrant.EncoderHarness;

/// <summary>Encodes a real desktop through <see cref="StreamPipeline"/> and reports its latency, quality inputs and allocations.</summary>
internal static class DdaEncode
{
    // Frames streamed before measuring, so each thread's first-use costs stay out of the results.
    private const int WarmupFrames = 8;

    public static int Run(EncodeCommand.Settings s, GpuAdapter adapter, ID3D12Device device)
    {
        var settings = new StreamSettings
        {
            BitrateBps = (long)(s.Mbps * 1_000_000),
            FrameRate = s.FpsGiven ? s.Fps : 0,
            PipelineDepth = s.Pipeline,
            TileColumns = s.TileColumns,
            TileRows = s.TileRows,
            VbvFrames = s.VbvFrames,
            MaxFrames = s.Frames + WarmupFrames,
            RateControl = s.RateControl,
            QualityVsSpeed = s.Speed,
        };

        var sink = new MeasuringSink(s, device);
        using var pipeline = new StreamPipeline(adapter, device, s.Display, settings, sink);
        Console.WriteLine($"Capturing {pipeline.OutputName}: {pipeline.Width}x{pipeline.Height} at {pipeline.RefreshRate:F2} Hz");
        Console.WriteLine($"Encoder: D3D12 Video Encode, {s.TileColumns}x{s.TileRows} tiles, VBV {s.VbvFrames} frame(s), {s.Mbps} Mbps at {pipeline.FrameRate} fps, rate control {s.RateControl?.ToString() ?? "by GPU"}, speed {s.Speed?.ToString() ?? "by GPU"}, pipeline depth {s.Pipeline}");
        try
        {
            sink.Open(pipeline);
            pipeline.Start();

            // DDA only delivers an image when the desktop changes.
            var lastCount = -1L;
            var lastProgress = Stopwatch.GetTimestamp();
            while (!pipeline.WaitForExit(250))
            {
                var count = sink.Received;
                if (count != lastCount)
                {
                    lastCount = count;
                    lastProgress = Stopwatch.GetTimestamp();
                }
                else if (Stopwatch.GetElapsedTime(lastProgress) > TimeSpan.FromSeconds(3))
                {
                    Console.WriteLine($"Stopped after {sink.Metrics.Frames} frames: the desktop did not change for 3 s. Put moving content on output {s.Display}.");
                    pipeline.Stop();
                    break;
                }
            }

            if (pipeline.State == StreamState.Faulted)
                Console.WriteLine(pipeline.StopReason);

            sink.Report(pipeline);
            return pipeline.State == StreamState.Faulted ? 1 : 0;
        }
        finally
        {
            sink.Dispose();
        }
    }

    private sealed class MeasuringSink(EncodeCommand.Settings s, ID3D12Device device) : IStreamSink, IDisposable
    {
        private StreamPipeline? _pipeline;
        private IvfWriter? _ivf;
        private TextureCopier? _copier;
        private FileStream? _dump;
        private byte[]? _dumpBuffer;
        private long _received;
        private long _outputBaseline;
        private long _outputAllocated;
        private long _captureBaseline;

        public StreamMetrics Metrics { get; } = new();

        public long Received => Volatile.Read(ref _received);

        public void Open(StreamPipeline pipeline)
        {
            _pipeline = pipeline;
            if (s.Output is not null)
                _ivf = new IvfWriter(File.Create(s.Output), (ushort)pipeline.Width, (ushort)pipeline.Height, 1, pipeline.FrameRate);

            if (s.SourceDump is not null)
            {
                _copier = new TextureCopier(device);
                _dump = File.Create(s.SourceDump);
            }
        }

        public void OnFrame(in StreamFrame frame, ReadOnlySpan<byte> temporalUnit)
        {
            Volatile.Write(ref _received, frame.Index + 1);
            var index = frame.Index - WarmupFrames;
            if (index < 0)
                return;

            if (index == 0)
            {
                _outputBaseline = GC.GetAllocatedBytesForCurrentThread();
                _captureBaseline = _pipeline!.CaptureThreadAllocatedBytes;
            }

            Metrics.Record(frame);
            _ivf?.WriteFrame(temporalUnit, (ulong)index);
            if (_copier is not null)
            {
                _dumpBuffer ??= new byte[_copier.SizeOf(frame.InputTexture)];
                _copier.Download(frame.InputTexture, _dumpBuffer);
                _dump!.Write(_dumpBuffer);
            }

            _outputAllocated = GC.GetAllocatedBytesForCurrentThread() - _outputBaseline;
        }

        public void Report(StreamPipeline pipeline)
        {
            if (Metrics.Frames == 0)
                return;

            var m = Metrics;
            var summary = m.Summarize();
            var captureAllocated = pipeline.CaptureThreadAllocatedBytes - _captureBaseline;
            var allocated = captureAllocated + _outputAllocated;
            static string P(LatencyHistogram h) => $"p50 {h.PercentileMicroseconds(50)}  p95 {h.PercentileMicroseconds(95)}  p99 {h.PercentileMicroseconds(99)}  max {h.MaxObservedMicroseconds}";
            Console.WriteLine();
            Console.WriteLine($"Frames: {m.Frames} new desktop images in {summary.Seconds:F2} s ({summary.FramesPerSecond:F0} fps), {m.MissedPresents} presents folded into later images");
            Console.WriteLine($"Present to acquire, us: {P(m.PresentToAcquire)}");
            Console.WriteLine($"Convert (GPU), us: {P(m.Convert)}");
            Console.WriteLine($"Encode latency (submit to output), us: {P(m.Encode)}");
            Console.WriteLine($"Header assembly, us: {P(m.Assemble)}");
            Console.WriteLine($"Capture to output (present to temporal unit), us: {P(m.CaptureToOutput)}");
            Console.WriteLine($"Bitrate: {summary.Mbps:F2} Mbps over the run vs {s.Mbps:F2} target; max frame {m.MaxFrameBytes / 1024.0:F1} KiB");
            Console.WriteLine($"GC during loop: {allocated / (double)m.Frames:F0} bytes allocated per frame ({allocated} in total: capture thread {captureAllocated}, output thread {_outputAllocated}{(s.SourceDump is null ? "" : ", including the source dump")}), {GC.CollectionCount(0)} gen0 collections since start");
            if (s.Output is not null)
                Console.WriteLine($"Wrote {s.Output}");
            if (s.SourceDump is not null)
                Console.WriteLine($"Wrote {s.SourceDump} (raw nv12, the converted encoder input)");
        }

        public void Dispose()
        {
            _ivf?.Dispose();
            _dump?.Dispose();
            _copier?.Dispose();
        }
    }
}
