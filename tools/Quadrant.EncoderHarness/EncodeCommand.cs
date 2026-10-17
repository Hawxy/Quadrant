using System.Diagnostics;
using DirectN;
using DirectN.Extensions.Com;
using Quadrant.Codec.Av1;
using Quadrant.Core.Metrics;
using Quadrant.Gpu;
using Quadrant.Interop;

namespace Quadrant.EncoderHarness;

/// <summary>
/// Encodes synthetic NV12 frames with one or more concurrent D3D12 AV1 encoder sessions and reports latency,
/// rate control accuracy and allocations.
/// </summary>
internal static class EncodeCommand
{
    internal sealed class Settings
    {
        public uint Width = 2560;
        public uint Height = 1440;
        public uint Fps = 240;
        public bool FpsGiven;
        public string Source = "synthetic";
        public int Display;
        public double Mbps = 30;
        public int Frames = 1200;
        public int UniqueFrames = 32;
        public uint TileColumns = 1;
        public uint TileRows = 1;
        public double VbvFrames = 16;
        public double MaxFrameFrames;
        public double VbvInitial = 1;
        public uint InitialQp;
        public uint IntraRefresh;
        public int Sessions = 1;
        public int Drop = -1;
        public int RecoverAfter = -1;
        public bool KeepDropped;
        public int Adapter = -1;
        public bool Realtime;
        public bool Stress;
        public bool Stagger;
        public bool Debug;
        public string? Output;
        public string? SourceDump;
        public string Backend = "d3d12";
        public string MfRecovery = "keyframe";
        public int Ltr;
        public int LtrInterval = 8;
        public int Pipeline = 2;
        public Av1RateControl? RateControl;
        public uint? Speed;
    }

    public static int Run(ReadOnlySpan<string> args)
    {
        if (!TryParse(args, out var settings))
            return 1;

        D3D12Device.DebugLayer = settings.Debug;
        var adapters = GpuAdapter.EnumerateHardware();
        try
        {
            var adapter = settings.Adapter >= 0 && settings.Adapter < adapters.Count ? adapters[settings.Adapter] : adapters[0];
            Console.WriteLine($"Adapter: {adapter}");
            if (settings.Backend == "mf")
            {
                foreach (var info in MfAv1Encoder.EnumerateHardwareEncoders())
                    Console.WriteLine($"MF AV1 encoder: {info.Name} ({info.HardwareVendorId})");

                using var d3d11 = D3D11Device.Create(adapter);
                var recovery = settings.MfRecovery;
                var refreshFrames = settings.IntraRefresh > 0 ? settings.IntraRefresh : 30u;
                return Encode(settings, (options, frames) => new MfHarnessEncoder(d3d11.Object, options, frames, adapter.VendorId, recovery, refreshFrames));
            }

            using var device = D3D12Device.Create(adapter).Device;
            try
            {
                if (settings.Source == "dda")
                    return DdaEncode.Run(settings, adapter, device.Object);

                return Encode(settings, (options, frames) => new D3D12HarnessEncoder(device.Object, options, frames));
            }
            finally
            {
                foreach (var message in D3D12DebugMessages.Drain(device.Object))
                    Console.WriteLine($"[d3d12] {message}");
            }
        }
        finally
        {
            foreach (var adapter in adapters)
                adapter.Dispose();
        }
    }

    private static int Encode(Settings s, Func<Av1EncoderOptions, IReadOnlyList<SourceFrame>, IHarnessEncoder> createEncoder)
    {
        var options = new Av1EncoderOptions
        {
            Width = s.Width,
            Height = s.Height,
            FrameRateNumerator = s.Fps,
            BitrateBps = (long)(s.Mbps * 1_000_000),
            VbvFrames = s.VbvFrames,
            MaxFrameSizeFrames = s.MaxFrameFrames,
            InitialVbvFullness = s.VbvInitial,
            InitialQp = s.InitialQp,
            TileColumns = s.TileColumns,
            TileRows = s.TileRows,
            IntraRefreshFrames = s.Backend == "mf" && s.MfRecovery == "gir" ? 0 : s.IntraRefresh,
            LtrFrames = s.Backend == "mf" && s.MfRecovery == "ltr" ? Math.Max(s.Ltr, 2) : s.Ltr,
            LtrMarkInterval = s.LtrInterval,
            PipelineDepth = s.Pipeline,
            RateControl = s.RateControl ?? Av1RateControl.DriverCbr,
            QualityVsSpeed = s.Speed,
        };

        Console.WriteLine($"Preparing {s.Sessions} session(s) with {s.UniqueFrames} {(s.Stress ? "stress" : "desktop")} {s.Width}x{s.Height} frames each...");
        var sessions = new Session[s.Sessions];
        try
        {
            for (var k = 0; k < sessions.Length; k++)
                sessions[k] = new Session(s, k, frames => createEncoder(options, frames));

            Console.WriteLine($"Encoder: {sessions[0].Encoder.Description}");
            Console.WriteLine($"Rate control: CBR {s.Mbps} Mbps at {s.Fps} fps");

            if (sessions.Length == 1)
            {
                sessions[0].Run(null);
            }
            else
            {
                using var barrier = new Barrier(sessions.Length);
                var threads = new Thread[sessions.Length];
                for (var k = 0; k < sessions.Length; k++)
                {
                    var session = sessions[k];
                    threads[k] = new Thread(() => session.Run(barrier)) { Name = $"Encode {k}" };
                    threads[k].Start();
                }

                foreach (var thread in threads)
                    thread.Join();
            }

            Console.WriteLine();
            foreach (var session in sessions)
                session.Report(sessions.Length > 1);

            if (sessions.Length > 1)
            {
                var worstP99 = sessions.Max(x => x.Gpu.PercentileMicroseconds(99));
                var totalFps = sessions.Sum(x => s.Frames / x.Elapsed.TotalSeconds);
                var captureP99 = s.Realtime ? $", worst p99 capture to output {sessions.Max(x => x.CaptureToOutput.PercentileMicroseconds(99))} us" : "";
                Console.WriteLine($"All sessions: {totalFps:F0} fps combined, worst p99 encode latency {worstP99} us{captureP99}");
            }

            return 0;
        }
        finally
        {
            foreach (var session in sessions)
                session?.Dispose();
        }
    }

    private sealed class Session : IDisposable
    {
        private readonly Settings _s;
        private readonly int _index;
        private readonly int _inputCount;
        private readonly byte[][]? _sources;
        private readonly long[] _sizes;
        private readonly string? _output;
        private long _totalBytes;
        private long _keyFrameBytes;
        private int _gen0;
        private long _allocated;

        public Session(Settings s, int index, Func<IReadOnlyList<SourceFrame>, IHarnessEncoder> createEncoder)
        {
            _s = s;
            _index = index;
            _sizes = new long[s.Frames];
            _inputCount = s.UniqueFrames;
            _sources = s.SourceDump is not null && index == 0 ? new byte[s.UniqueFrames][] : null;
            _output = s.Output is null || s.Sessions == 1 ? s.Output : Path.ChangeExtension(s.Output, $".s{index}.ivf");

            var frames = new SourceFrame[s.UniqueFrames];
            for (var i = 0; i < frames.Length; i++)
            {
                var (luma, chroma) = SyntheticFrames.Generate((int)s.Width, (int)s.Height, i, s.Stress);
                frames[i] = new SourceFrame(luma, chroma);
                if (_sources is not null)
                    _sources[i] = [.. luma, .. chroma];
            }

            Encoder = createEncoder(frames);
        }

        public IHarnessEncoder Encoder { get; }

        public LatencyHistogram Gpu { get; } = new();

        public LatencyHistogram Assemble { get; } = new();

        /// <summary>From the time a paced frame is due (its capture time) until its temporal unit is assembled.</summary>
        public LatencyHistogram CaptureToOutput { get; } = new();

        public TimeSpan Elapsed { get; private set; }

        public void Run(Barrier? barrier)
        {
            using var ivf = _output is null ? null : new IvfWriter(File.Create(_output), (ushort)_s.Width, (ushort)_s.Height, 1, _s.Fps);
            var period = Stopwatch.Frequency / (double)_s.Fps;

            // One warm-up frame keeps first-use costs (shader caches, page faults, the thread's first timed waits) out of
            // the measurements, so it goes through every wait the loop uses.
            using var timer = new HighResolutionTimer();
            Encoder.Submit(0, forceKeyFrame: true);
            Encoder.WaitForOutput(Stopwatch.GetTimestamp() + (Stopwatch.Frequency / 1000));
            Encoder.WaitForOutput(long.MaxValue);
            Encoder.Collect();
            timer.WaitUntil(Stopwatch.GetTimestamp() + (Stopwatch.Frequency / 10_000));

            using var mmcss = MmcssScope.Enter("Games");
            barrier?.SignalAndWait();
            var gc = new GcMonitor();
            // Staggered sessions capture at evenly spread phases of the frame period instead of all at once.
            var start = Stopwatch.GetTimestamp() + (_s.Stagger ? (long)(_index * period / _s.Sessions) : 0);
            var depth = Encoder.PipelineDepth;
            var firstFrame = -1L;
            var lastGoodBeforeDrop = -1L;
            var submitted = 0;
            var collected = 0;
            while (collected < _s.Frames)
            {
                var inFlight = submitted - collected;
                var canSubmit = submitted < _s.Frames && inFlight < depth;
                var due = start + (long)(submitted * period);
                if (canSubmit && (!_s.Realtime || Stopwatch.GetTimestamp() >= due))
                {
                    var i = submitted++;

                    // Loss feedback reaches the encoder RecoverAfter frames after the drop (about one round trip).
                    // Backends that cannot re-reference an older frame recover with a key frame instead.
                    var recover = _s.Drop >= 0 && _s.RecoverAfter >= 0 && i == _s.Drop + _s.RecoverAfter;
                    var forceKeyFrame = i == 0 || (recover && !Encoder.RecoverFrom(lastGoodBeforeDrop));
                    var frameNumber = Encoder.Submit(i % _inputCount, forceKeyFrame);
                    if (i == 0)
                        firstFrame = frameNumber;
                    if (i == _s.Drop - 1)
                        lastGoodBeforeDrop = frameNumber;
                    continue;
                }

                if (inFlight == 0)
                {
                    timer.WaitUntil(due);
                    continue;
                }

                // Collect the oldest frame as soon as it completes, waking in time to submit the next one when it is due.
                if (!Encoder.WaitForOutput(_s.Realtime && canSubmit ? due : long.MaxValue))
                    continue;

                var frame = Encoder.Collect();
                var output = Stopwatch.GetTimestamp();
                var index = (int)(frame.FrameNumber - firstFrame);
                collected++;
                Gpu.RecordTicks(frame.GpuTicks);
                Assemble.RecordTicks(frame.AssembleTicks);
                if (_s.Realtime)
                    CaptureToOutput.RecordTicks(output - (start + (long)(index * period)));

                _sizes[index] = frame.Length;
                _totalBytes += frame.Length;
                if (frame.IsKeyFrame)
                    _keyFrameBytes = frame.Length;

                // A dropped frame never reaches the decoder, as if its packets were lost.
                if (index != _s.Drop || _s.KeepDropped)
                    ivf?.WriteFrame(Encoder.EncodedData, (ulong)index);
            }

            Elapsed = Stopwatch.GetElapsedTime(start);
            _gen0 = gc.Gen0Collections;
            _allocated = gc.ThreadAllocatedBytes;
        }

        public void Report(bool labelled)
        {
            var prefix = labelled ? $"[session {_index}] " : "";
            var sizes = (long[])_sizes.Clone();
            Array.Sort(sizes);
            var budgetBytes = _s.Mbps * 1_000_000 / 8 / _s.Fps;
            var actualMbps = _totalBytes * 8.0 / (_s.Frames / (double)_s.Fps) / 1_000_000;

            Console.WriteLine($"{prefix}Frames: {_s.Frames} in {Elapsed.TotalSeconds:F2} s ({_s.Frames / Elapsed.TotalSeconds:F0} fps{(_s.Realtime ? ", paced" : ", unpaced")})");
            Console.WriteLine($"{prefix}Encode latency (submit to output), us: p50 {Gpu.PercentileMicroseconds(50)}  p95 {Gpu.PercentileMicroseconds(95)}  p99 {Gpu.PercentileMicroseconds(99)}  max {Gpu.MaxObservedMicroseconds}");
            Console.WriteLine($"{prefix}Header assembly, us: p50 {Assemble.PercentileMicroseconds(50)}  p99 {Assemble.PercentileMicroseconds(99)}  max {Assemble.MaxObservedMicroseconds}");
            if (_s.Realtime)
                Console.WriteLine($"{prefix}Capture to output, us: p50 {CaptureToOutput.PercentileMicroseconds(50)}  p95 {CaptureToOutput.PercentileMicroseconds(95)}  p99 {CaptureToOutput.PercentileMicroseconds(99)}  max {CaptureToOutput.MaxObservedMicroseconds}");
            Console.WriteLine($"{prefix}Bitrate: {actualMbps:F2} Mbps actual vs {_s.Mbps:F2} target ({(actualMbps / _s.Mbps - 1) * 100:+0.0;-0.0}%)");
            Console.WriteLine($"{prefix}Frame size, KiB: p50 {sizes[sizes.Length / 2] / 1024.0:F1}  p99 {sizes[(int)(sizes.Length * 0.99)] / 1024.0:F1}  max {sizes[^1] / 1024.0:F1}  budget {budgetBytes / 1024:F1}  key {_keyFrameBytes / 1024.0:F1}");
            Console.WriteLine($"{prefix}GC during loop: {_gen0} gen0 collections, {_allocated / (double)_s.Frames:F0} bytes allocated per frame ({_allocated} in total)");
            if (Encoder.RunNotes is { } notes)
                Console.WriteLine($"{prefix}{notes}");
            if (_output is not null)
                Console.WriteLine($"{prefix}Wrote {_output}{(_s.Drop >= 0 ? $" (frame {_s.Drop} dropped)" : "")}");

            if (_sources is not null)
            {
                // Raw NV12 in output order (dropped frame omitted), for PSNR comparison against the decoded stream.
                using var dump = File.Create(_s.SourceDump!);
                for (var i = 0; i < _s.Frames; i++)
                {
                    if (i != _s.Drop || _s.KeepDropped)
                        dump.Write(_sources[i % _sources.Length]);
                }

                Console.WriteLine($"{prefix}Wrote {_s.SourceDump} (raw nv12)");
            }
        }

        public void Dispose() => Encoder?.Dispose();
    }

    private static bool Has(D3D12_VIDEO_ENCODER_SUPPORT_FLAGS flags, D3D12_VIDEO_ENCODER_SUPPORT_FLAGS flag) => (flags & flag) != 0;

    private static bool TryParse(ReadOnlySpan<string> args, out Settings settings)
    {
        const string usage = "Options: --size WxH --fps N --mbps N --frames N --unique N --tiles CxR --vbv N --max-frame N --vbv-initial F --initial-qp N --intra-refresh N " +
                             "--sessions N --drop N --recover-after N --keep-dropped --adapter N --backend d3d12|mf --mf-recovery keyframe|ltr|gir --ltr N --ltr-interval N --pipeline N --rc driver|qp --speed N --source synthetic|dda --display N --out file.ivf --dump-source file.nv12 --realtime --stagger --stress --debug";

        settings = new Settings();
        for (var i = 0; i < args.Length; i++)
        {
            var name = args[i];
            switch (name)
            {
                case "--realtime": settings.Realtime = true; continue;
                case "--stress": settings.Stress = true; continue;
                case "--stagger": settings.Stagger = true; continue;
                case "--debug": settings.Debug = true; continue;
                case "--keep-dropped": settings.KeepDropped = true; continue;
            }

            if (i + 1 >= args.Length)
            {
                Console.Error.WriteLine($"Missing value for {name}. {usage}");
                return false;
            }

            var value = args[++i];
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            switch (name)
            {
                case "--size":
                    var parts = value.Split('x');
                    settings.Width = uint.Parse(parts[0], inv);
                    settings.Height = uint.Parse(parts[1], inv);
                    break;
                case "--tiles":
                    var tiles = value.Split('x');
                    settings.TileColumns = uint.Parse(tiles[0], inv);
                    settings.TileRows = uint.Parse(tiles[1], inv);
                    break;
                case "--fps": settings.Fps = uint.Parse(value, inv); settings.FpsGiven = true; break;
                case "--source": settings.Source = value; break;
                case "--display": settings.Display = int.Parse(value, inv); break;
                case "--mbps": settings.Mbps = double.Parse(value, inv); break;
                case "--frames": settings.Frames = int.Parse(value, inv); break;
                case "--unique": settings.UniqueFrames = int.Parse(value, inv); break;
                case "--vbv": settings.VbvFrames = double.Parse(value, inv); break;
                case "--max-frame": settings.MaxFrameFrames = double.Parse(value, inv); break;
                case "--vbv-initial": settings.VbvInitial = double.Parse(value, inv); break;
                case "--initial-qp": settings.InitialQp = uint.Parse(value, inv); break;
                case "--intra-refresh": settings.IntraRefresh = uint.Parse(value, inv); break;
                case "--sessions": settings.Sessions = int.Parse(value, inv); break;
                case "--drop": settings.Drop = int.Parse(value, inv); break;
                case "--recover-after": settings.RecoverAfter = int.Parse(value, inv); break;
                case "--adapter": settings.Adapter = int.Parse(value, inv); break;
                case "--out": settings.Output = value; break;
                case "--backend": settings.Backend = value; break;
                case "--mf-recovery": settings.MfRecovery = value; break;
                case "--ltr": settings.Ltr = int.Parse(value, inv); break;
                case "--ltr-interval": settings.LtrInterval = int.Parse(value, inv); break;
                case "--pipeline": settings.Pipeline = int.Parse(value, inv); break;
                case "--dump-source": settings.SourceDump = value; break;
                case "--rc" when value is "driver" or "qp": settings.RateControl = value == "qp" ? Av1RateControl.PerFrameQp : Av1RateControl.DriverCbr; break;
                case "--speed": settings.Speed = uint.Parse(value, inv); break;
                default:
                    Console.Error.WriteLine($"Unknown option {name}. {usage}");
                    return false;
            }
        }

        return true;
    }
}
