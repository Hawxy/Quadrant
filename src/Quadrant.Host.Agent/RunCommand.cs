using System.Diagnostics;
using System.Globalization;
using DirectN;
using DirectN.Extensions.Com;
using Quadrant.Capture;
using Quadrant.Gpu;

namespace Quadrant.Host.Agent;

/// <summary>Streams the selected monitors until Ctrl+C or the time limit, printing one line per stream per second.</summary>
internal static class RunCommand
{
    private const string Usage =
        "Options: --monitors all|<adapter>:<output>,...|DISPLAYn,... --mbps N (per stream) --fps N --pipeline N --tiles CxR --out DIR --seconds N " +
        "--log FILE --stop-event NAME --supervisor PID";

    private sealed class Options
    {
        public string Monitors = "all";
        public double Mbps = 30;
        public uint Fps;
        public int Pipeline = 2;
        public uint TileColumns = 1;
        public uint TileRows = 1;
        public string? OutputDirectory;
        public double Seconds;
        public string? LogFile;
        public string? StopEvent;
        public int Supervisor;
    }

    /// <summary>One selected monitor and its current pipeline, rebuilt when the monitor changes mode.</summary>
    private sealed class Stream(GpuAdapter adapter, int adapterIndex, DisplayOutput output)
    {
        public GpuAdapter Adapter { get; } = adapter;
        public int AdapterIndex { get; } = adapterIndex;
        public DisplayOutput Output { get; } = output;
        public StreamPipeline? Pipeline { get; set; }
        public StreamMonitor? Monitor { get; set; }
        public long CaptureAllocatedAtLastLine { get; set; }
        public int Generation { get; set; }
        public bool Ended { get; set; }
        public string Label => $"{AdapterIndex}:{Output.Index} {Output.Name}";
    }

    public static int Execute(ReadOnlySpan<string> args)
    {
        if (!TryParse(args, out var options))
            return 1;

        // Started by the service there is no console, so output goes to a log file.
        if (options.LogFile is not null)
        {
            var log = new StreamWriter(new FileStream(options.LogFile, FileMode.Append, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
            Console.SetOut(log);
            Console.SetError(log);
        }

        var adapters = GpuAdapter.EnumerateHardware();
        var devices = new Dictionary<int, IComObject<ID3D12Device>>();
        var streams = new List<Stream>();
        using var stop = new ManualResetEventSlim();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Set();
        };

        // The service stops the agent by signalling a named event; if the service itself dies, the agent stops too.
        if (options.StopEvent is not null)
        {
            var stopEvent = EventWaitHandle.OpenExisting(options.StopEvent);
            new Thread(() =>
            {
                stopEvent.WaitOne();
                stop.Set();
            }) { IsBackground = true, Name = "Stop event" }.Start();
        }

        if (options.Supervisor != 0)
        {
            var supervisor = System.Diagnostics.Process.GetProcessById(options.Supervisor);
            new Thread(() =>
            {
                supervisor.WaitForExit();
                Console.WriteLine("The supervising service exited; stopping.");
                stop.Set();
            }) { IsBackground = true, Name = "Supervisor watch" }.Start();
        }

        try
        {
            for (var a = 0; a < adapters.Count; a++)
            {
                foreach (var output in DisplayOutputs.Enumerate(adapters[a]))
                {
                    if (IsSelected(options.Monitors, a, output))
                        streams.Add(new Stream(adapters[a], a, output));
                }
            }

            if (streams.Count == 0)
            {
                Console.Error.WriteLine($"No monitor matches '{options.Monitors}'. Run 'list' to see them.");
                return 1;
            }

            foreach (var stream in streams)
                Start(stream, options, devices);

            var started = Stopwatch.GetTimestamp();
            Console.WriteLine("Streaming; press Ctrl+C to stop.");
            while (!stop.Wait(1000))
            {
                foreach (var stream in streams)
                    Supervise(stream, options, devices);

                if (streams.TrueForAll(s => s.Ended))
                    break;

                if (options.Seconds > 0 && Stopwatch.GetElapsedTime(started).TotalSeconds >= options.Seconds)
                    break;
            }

            Console.WriteLine();
            foreach (var stream in streams)
                End(stream, "Total");

            return 0;
        }
        finally
        {
            foreach (var stream in streams)
            {
                stream.Pipeline?.Dispose();
                stream.Monitor?.Dispose();
            }

            foreach (var device in devices.Values)
                device.Dispose();

            foreach (var adapter in adapters)
                adapter.Dispose();
        }
    }

    private static void Start(Stream stream, Options options, Dictionary<int, IComObject<ID3D12Device>> devices)
    {
        if (!devices.TryGetValue(stream.AdapterIndex, out var device))
            devices[stream.AdapterIndex] = device = D3D12Device.Create(stream.Adapter).Device;

        var settings = new StreamSettings
        {
            BitrateBps = (long)(options.Mbps * 1_000_000),
            FrameRate = options.Fps,
            PipelineDepth = options.Pipeline,
            TileColumns = options.TileColumns,
            TileRows = options.TileRows,
        };

        var monitor = new StreamMonitor();
        StreamPipeline pipeline;
        try
        {
            pipeline = new StreamPipeline(stream.Adapter, device.Object, stream.Output.Index, settings, monitor);
        }
        catch (Exception e)
        {
            Console.WriteLine($"[{stream.Label}] cannot start: {e.Message}");
            monitor.Dispose();
            stream.Ended = true;
            return;
        }

        if (options.OutputDirectory is not null)
        {
            Directory.CreateDirectory(options.OutputDirectory);
            var name = $"{stream.Output.Name.TrimStart('\\', '.')}{(stream.Generation > 0 ? $"-{stream.Generation + 1}" : "")}.ivf";
            monitor.WriteTo(Path.Combine(options.OutputDirectory, name), pipeline);
        }

        stream.Pipeline = pipeline;
        stream.Monitor = monitor;
        stream.CaptureAllocatedAtLastLine = 0;
        Console.WriteLine($"[{stream.Label}] {pipeline.Width}x{pipeline.Height} at {pipeline.RefreshRate:F2} Hz, {options.Mbps} Mbps CBR at {pipeline.FrameRate} fps, pipeline depth {options.Pipeline}");
        pipeline.Start();
    }

    private static void Supervise(Stream stream, Options options, Dictionary<int, IComObject<ID3D12Device>> devices)
    {
        if (stream.Ended || stream.Pipeline is not { } pipeline || stream.Monitor is not { } monitor)
            return;

        if (pipeline.State is StreamState.Stopped or StreamState.Faulted)
        {
            if (pipeline.ModeChanged)
            {
                End(stream, $"Restarting after a mode change; until then");
                stream.Generation++;
                stream.Ended = false;
                Start(stream, options, devices);
                return;
            }

            End(stream, pipeline.StopReason ?? "Stopped");
            return;
        }

        var latest = monitor.Latest;
        var captureAllocated = pipeline.CaptureThreadAllocatedBytes;
        var allocated = captureAllocated - stream.CaptureAllocatedAtLastLine + latest.OutputAllocated;
        stream.CaptureAllocatedAtLastLine = captureAllocated;
        if (latest.Timestamp == 0)
            Console.WriteLine($"[{stream.Label}] starting");
        else if (Stopwatch.GetElapsedTime(latest.Timestamp) < TimeSpan.FromSeconds(1.5))
            Console.WriteLine($"[{stream.Label}] {latest.Summary}  alloc {allocated} B");
        else
            Console.WriteLine($"[{stream.Label}] idle: nothing on the monitor changed ({pipeline.UnchangedImages} unchanged presents skipped so far)");
    }

    private static void End(Stream stream, string reason)
    {
        if (stream.Pipeline is not { } pipeline || stream.Monitor is not { } monitor)
            return;

        pipeline.Stop();
        var total = monitor.Total.Summarize();
        Console.WriteLine($"[{stream.Label}] {reason}: {total.Frames} frames in {total.Seconds:F1} s, {total}");
        pipeline.Dispose();
        monitor.Dispose();
        stream.Pipeline = null;
        stream.Monitor = null;
        stream.Ended = true;
    }

    private static bool IsSelected(string selection, int adapter, DisplayOutput output)
    {
        if (selection == "all")
            return true;

        foreach (var item in selection.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (item == $"{adapter}:{output.Index}" || output.Name.EndsWith(item, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool TryParse(ReadOnlySpan<string> args, out Options options)
    {
        options = new Options();
        var inv = CultureInfo.InvariantCulture;
        for (var i = 0; i < args.Length; i++)
        {
            var name = args[i];
            if (i + 1 >= args.Length)
            {
                Console.Error.WriteLine($"Missing value for {name}. {Usage}");
                return false;
            }

            var value = args[++i];
            switch (name)
            {
                case "--monitors": options.Monitors = value; break;
                case "--mbps": options.Mbps = double.Parse(value, inv); break;
                case "--fps": options.Fps = uint.Parse(value, inv); break;
                case "--pipeline": options.Pipeline = int.Parse(value, inv); break;
                case "--out": options.OutputDirectory = value; break;
                case "--seconds": options.Seconds = double.Parse(value, inv); break;
                case "--log": options.LogFile = value; break;
                case "--stop-event": options.StopEvent = value; break;
                case "--supervisor": options.Supervisor = int.Parse(value, inv); break;
                case "--tiles":
                    var tiles = value.Split('x');
                    options.TileColumns = uint.Parse(tiles[0], inv);
                    options.TileRows = uint.Parse(tiles[1], inv);
                    break;
                default:
                    Console.Error.WriteLine($"Unknown option {name}. {Usage}");
                    return false;
            }
        }

        return true;
    }
}
