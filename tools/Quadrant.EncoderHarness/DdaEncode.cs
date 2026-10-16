using System.Diagnostics;
using DirectN;
using DirectN.Extensions.Com;
using Quadrant.Capture;
using Quadrant.Codec.Av1;
using Quadrant.Core.Metrics;
using Quadrant.Gpu;
using Quadrant.Interop;

namespace Quadrant.EncoderHarness;

/// <summary>
/// Encodes a real desktop: DDA capture into shared textures, BGRA to NV12 on a compute queue, then D3D12 AV1 encode.
/// A capture thread acquires, converts and submits each new desktop image while the calling thread collects encoded
/// frames, with up to the pipeline depth in flight. The GPU queues chain through fences.
/// </summary>
internal static class DdaEncode
{
    public static int Run(EncodeCommand.Settings s, GpuAdapter adapter, ID3D12Device device)
    {
        // One texture more than the frames in flight, so the next image can be prepared while the pipeline is full.
        var ring = s.Pipeline + 1;
        using var capture = new DdaCapture(adapter, device, s.Display, ring);
        var fps = s.FpsGiven ? s.Fps : (uint)Math.Max(1, Math.Round(capture.RefreshRate));
        Console.WriteLine($"Capturing {capture.OutputName}: {capture.Width}x{capture.Height} at {capture.RefreshRate:F2} Hz");

        var options = new Av1EncoderOptions
        {
            Width = capture.Width,
            Height = capture.Height,
            FrameRateNumerator = fps,
            BitrateBps = (long)(s.Mbps * 1_000_000),
            VbvFrames = s.VbvFrames,
            MaxFrameSizeFrames = s.MaxFrameFrames,
            TileColumns = s.TileColumns,
            TileRows = s.TileRows,
            PipelineDepth = s.Pipeline,
        };

        var targets = new IComObject<ID3D12Resource>[ring];
        var targetPtrs = new nint[ring];
        try
        {
            for (var i = 0; i < ring; i++)
            {
                targets[i] = Nv12Converter.CreateTarget(device, capture.Width, capture.Height);
                targetPtrs[i] = ComInterop.InterfacePointer(targets[i]);
            }

            using var converter = new Nv12Converter(device, capture.Width, capture.Height, capture.Textures, targetPtrs, ring);
            using var encoder = new D3D12Av1Encoder(device, options);
            Console.WriteLine($"Encoder: D3D12 Video Encode, {options.TileColumns}x{options.TileRows} tiles, VBV {options.VbvFrames} frame(s), CBR {s.Mbps} Mbps at {fps} fps, pipeline depth {options.PipelineDepth}");
            return new Loop(s, device, fps, capture, converter, encoder, targetPtrs).Run();
        }
        finally
        {
            foreach (var target in targets)
                target?.Dispose();
        }
    }

    private readonly record struct FrameInfo(int Index, CapturedFrame Captured, ulong Converted, int Target);

    private sealed class Loop(EncodeCommand.Settings s, ID3D12Device device, uint fps, DdaCapture capture, Nv12Converter converter, D3D12Av1Encoder encoder, nint[] targets)
    {
        // Frames encoded before measuring, so each thread's first-use costs stay out of the results.
        private const int WarmupFrames = 8;

        private readonly SemaphoreSlim _free = new(encoder.PipelineDepth);
        private readonly SemaphoreSlim _ready = new(0);
        private readonly FrameInfo[] _frames = new FrameInfo[targets.Length];
        private readonly LatencyHistogram _convert = new();
        private readonly LatencyHistogram _encode = new();
        private readonly LatencyHistogram _assemble = new();
        private readonly LatencyHistogram _presentToAcquire = new();
        private readonly LatencyHistogram _captureToOutput = new();
        private readonly long[] _sizes = new long[s.Frames];
        private long _missed;
        private long _producerAllocated;
        private string? _stopReason;

        public int Run()
        {
            using var ivf = s.Output is null ? null : new IvfWriter(File.Create(s.Output), (ushort)capture.Width, (ushort)capture.Height, 1, fps);
            using var copier = s.SourceDump is null ? null : new TextureCopier(device);
            using var dump = s.SourceDump is null ? null : File.Create(s.SourceDump);
            var dumpBuffer = copier is null ? null : new byte[copier.SizeOf(targets[0])];

            var producer = new Thread(Produce) { Name = "Capture" };
            producer.Start();

            using var mmcss = MmcssScope.Enter("Capture");
            var gen0 = 0;
            var collectorAllocated = 0L;
            var start = 0L;
            var end = 0L;
            var frames = 0;
            for (var sequence = 0; ; sequence++)
            {
                _ready.Wait();
                if (encoder.FramesInFlight == 0)
                    break;

                var frame = encoder.Collect();
                var output = Stopwatch.GetTimestamp();
                var info = _frames[sequence % _frames.Length];
                if (info.Index == 0)
                {
                    start = info.Captured.PresentTimestamp;
                    gen0 = GC.CollectionCount(0);
                    collectorAllocated = GC.GetAllocatedBytesForCurrentThread();
                }

                if (info.Index >= 0)
                {
                    _convert.RecordTicks(converter.GpuTicks(info.Converted));
                    _encode.RecordTicks(frame.GpuTicks);
                    _assemble.RecordTicks(frame.AssembleTicks);
                    _presentToAcquire.RecordTicks(info.Captured.AcquiredTimestamp - info.Captured.PresentTimestamp);
                    _captureToOutput.RecordTicks(output - info.Captured.PresentTimestamp);
                    _missed += Math.Max(0, info.Captured.AccumulatedFrames - 1);
                    _sizes[info.Index] = frame.Length;
                    ivf?.WriteFrame(encoder.EncodedData, (ulong)info.Index);
                    if (copier is not null)
                    {
                        copier.Download(targets[info.Target], dumpBuffer);
                        dump!.Write(dumpBuffer);
                    }

                    end = output;
                    frames = info.Index + 1;
                }

                _free.Release();
            }

            collectorAllocated = GC.GetAllocatedBytesForCurrentThread() - collectorAllocated;
            producer.Join();
            if (_stopReason is not null)
                Console.WriteLine(_stopReason);

            Report(frames, Stopwatch.GetElapsedTime(start, end), GC.CollectionCount(0) - gen0, _producerAllocated, collectorAllocated);
            return 0;
        }

        private void Produce()
        {
            using var mmcss = MmcssScope.Enter("Capture");
            var allocated = 0L;
            for (var i = -WarmupFrames; i < s.Frames; i++)
            {
                if (i == 0)
                    allocated = GC.GetAllocatedBytesForCurrentThread();

                // The first acquire after opening the duplication always returns the current desktop image.
                var waiting = Stopwatch.GetTimestamp();
                CapturedFrame captured;
                while (!capture.TryAcquire(100, out captured))
                {
                    if (Stopwatch.GetElapsedTime(waiting) > TimeSpan.FromSeconds(3))
                    {
                        _stopReason = $"Stopped after {Math.Max(i, 0)} frames: the desktop did not change for 3 s. Put moving content on output {s.Display}.";
                        goto done;
                    }
                }

                _free.Wait();
                var sequence = i + WarmupFrames;
                var target = sequence % targets.Length;
                var converted = converter.Convert(captured.Slot, target, capture.FencePointer, captured.FenceValue);
                capture.SetReader(captured.Slot, converter.Queue, converted);
                _frames[sequence % _frames.Length] = new FrameInfo(i, captured, converted, target);
                encoder.Submit(targets[target], forceKeyFrame: i == -WarmupFrames || i == 0, converter.Queue.FencePointer, converted);
                _ready.Release();
            }

            done:
            _producerAllocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
            _ready.Release();
        }

        private void Report(int frames, TimeSpan elapsed, int gen0, long captureAllocated, long outputAllocated)
        {
            if (frames == 0)
                return;

            var sizes = _sizes.AsSpan(0, frames).ToArray();
            Array.Sort(sizes);
            long total = 0;
            foreach (var size in sizes)
                total += size;

            static string P(LatencyHistogram h) => $"p50 {h.PercentileMicroseconds(50)}  p95 {h.PercentileMicroseconds(95)}  p99 {h.PercentileMicroseconds(99)}  max {h.MaxObservedMicroseconds}";
            Console.WriteLine();
            Console.WriteLine($"Frames: {frames} new desktop images in {elapsed.TotalSeconds:F2} s ({frames / elapsed.TotalSeconds:F0} fps), {_missed} presents folded into later images");
            Console.WriteLine($"Present to acquire, us: {P(_presentToAcquire)}");
            Console.WriteLine($"Convert (GPU), us: {P(_convert)}");
            Console.WriteLine($"Encode latency (submit to output), us: {P(_encode)}");
            Console.WriteLine($"Header assembly, us: {P(_assemble)}");
            Console.WriteLine($"Capture to output (present to temporal unit), us: {P(_captureToOutput)}");
            Console.WriteLine($"Bitrate: {total * 8.0 / elapsed.TotalSeconds / 1_000_000:F2} Mbps over the run vs {s.Mbps:F2} target; frame size p50 {sizes[sizes.Length / 2] / 1024.0:F1} KiB, max {sizes[^1] / 1024.0:F1} KiB");
            var allocated = captureAllocated + outputAllocated;
            Console.WriteLine($"GC during loop: {gen0} gen0 collections, {allocated / (double)frames:F0} bytes allocated per frame ({allocated} in total: capture thread {captureAllocated}, output thread {outputAllocated}{(s.SourceDump is null ? "" : ", including the source dump")})");
            if (s.Output is not null)
                Console.WriteLine($"Wrote {s.Output}");
            if (s.SourceDump is not null)
                Console.WriteLine($"Wrote {s.SourceDump} (raw nv12, the converted encoder input)");
        }
    }
}
