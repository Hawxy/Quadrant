using System.Diagnostics;
using System.Globalization;
using Quadrant.Transport.Hosting;
using Quadrant.Transport.Security;

namespace Quadrant.Host.Agent;

/// <summary>
/// Streams the selected monitors locally until Ctrl+C or the time limit, printing one line per stream per second.
/// <c>--take-over on</c> turns the other screens off meanwhile, as a session does, to test that without a client.
/// </summary>
internal static class RunCommand
{
    private const string Usage =
        "Options: --monitors all|<adapter>:<output>,...|DISPLAYn,... --mbps N (per stream) --fps N --pipeline N --tiles CxR --out DIR --seconds N --take-over on|off " +
        AgentLifetime.Usage;

    private sealed class Options
    {
        public string Monitors = "all";
        public double Mbps = 30;
        public string? OutputDirectory;
        public double Seconds;
        public bool TakeOver;
        public EncoderOptions Encoder = new();
    }

    /// <summary>One selected monitor and its current pipeline, rebuilt when the monitor changes mode.</summary>
    private sealed class Stream(AgentMonitor monitor)
    {
        public AgentMonitor Monitor { get; } = monitor;
        public StreamPipeline? Pipeline { get; set; }
        public StreamMonitor? Metrics { get; set; }
        public AllocationTracker Allocations { get; } = new();
        public int Generation { get; set; }
        public bool Ended { get; set; }
    }

    public static int Execute(ReadOnlySpan<string> args)
    {
        using var lifetime = new AgentLifetime();
        if (!TryParse(args, lifetime, out var options))
            return 1;

        lifetime.Start();
        using var catalog = new MonitorCatalog();
        using var screens = options.TakeOver ? new SessionScreens(LocalHost.TakeoverFilePath(SecureDirectory.Prepare(ServeOptions.DefaultDataDirectory))) : null;
        var streams = new List<Stream>();
        try
        {
            var selected = catalog.Monitors().FindAll(m => m.Matches(options.Monitors));
            if (selected.Count == 0)
            {
                Console.Error.WriteLine($"No monitor matches '{options.Monitors}'. Run 'list' to see them.");
                return 1;
            }

            if (screens is not null)
            {
                if (screens.RecoverLeftover() is { } recovered)
                    Console.WriteLine(recovered);

                var names = selected.ConvertAll(m => m.Output.Name);
                Console.WriteLine(screens.Show("run", names, names[0], positions: null, turnOffOthers: true) ?? "Turned off the other screens until this run ends.");
                var now = catalog.Monitors();
                selected = [.. selected.Select(m => now.Find(m.IsSame)).OfType<AgentMonitor>()];
            }

            foreach (var monitor in selected)
                streams.Add(new Stream(monitor));

            foreach (var stream in streams)
                Start(stream, options, catalog);

            var started = Stopwatch.GetTimestamp();
            Console.WriteLine("Streaming; press Ctrl+C to stop.");
            while (!lifetime.Wait(1000))
            {
                foreach (var stream in streams)
                    Supervise(stream, options, catalog);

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
                stream.Metrics?.Dispose();
            }
        }
    }

    private static void Start(Stream stream, Options options, MonitorCatalog catalog)
    {
        var settings = options.Encoder.Settings((long)(options.Mbps * 1_000_000));
        var metrics = new StreamMonitor();
        StreamPipeline pipeline;
        try
        {
            pipeline = new StreamPipeline(stream.Monitor.Adapter, catalog.Device(stream.Monitor), stream.Monitor.Output.Index, settings, metrics);
        }
        catch (Exception e)
        {
            Console.WriteLine($"[{stream.Monitor.Label}] cannot start: {e.Message}");
            metrics.Dispose();
            stream.Ended = true;
            return;
        }

        if (options.OutputDirectory is not null)
        {
            Directory.CreateDirectory(options.OutputDirectory);
            var name = $"{stream.Monitor.Output.Name.TrimStart('\\', '.')}{(stream.Generation > 0 ? $"-{stream.Generation + 1}" : "")}.ivf";
            metrics.WriteTo(Path.Combine(options.OutputDirectory, name), pipeline);
        }

        stream.Pipeline = pipeline;
        stream.Metrics = metrics;
        stream.Allocations.Reset();
        Console.WriteLine($"[{stream.Monitor.Label}] {pipeline.Width}x{pipeline.Height} at {pipeline.RefreshRate:F2} Hz, {options.Mbps} Mbps CBR at {pipeline.FrameRate} fps, pipeline depth {settings.PipelineDepth}");
        pipeline.Start();
    }

    private static void Supervise(Stream stream, Options options, MonitorCatalog catalog)
    {
        if (stream.Ended || stream.Pipeline is not { } pipeline || stream.Metrics is not { } metrics)
            return;

        if (pipeline.State is StreamState.Stopped or StreamState.Faulted)
        {
            if (pipeline.ModeChanged)
            {
                End(stream, "Restarting after a mode change; until then");
                stream.Generation++;
                stream.Ended = false;
                Start(stream, options, catalog);
                return;
            }

            End(stream, pipeline.StopReason ?? "Stopped");
            return;
        }

        Console.WriteLine($"[{stream.Monitor.Label}] {StatusLine.Format(pipeline, metrics.Latest, stream.Allocations)}");
    }

    private static void End(Stream stream, string reason)
    {
        if (stream.Pipeline is not { } pipeline || stream.Metrics is not { } metrics)
            return;

        pipeline.Stop();
        Console.WriteLine($"[{stream.Monitor.Label}] {reason}: {StatusLine.Total(metrics)}");
        pipeline.Dispose();
        metrics.Dispose();
        stream.Pipeline = null;
        stream.Metrics = null;
        stream.Ended = true;
    }

    private static bool TryParse(ReadOnlySpan<string> args, AgentLifetime lifetime, out Options options)
    {
        var parsed = options = new Options();
        var inv = CultureInfo.InvariantCulture;
        return lifetime.TryParse(args, parsed.Encoder, Usage, (name, value) =>
        {
            switch (name)
            {
                case "--monitors": parsed.Monitors = value; return true;
                case "--mbps": parsed.Mbps = double.Parse(value, inv); return true;
                case "--out": parsed.OutputDirectory = value; return true;
                case "--seconds": parsed.Seconds = double.Parse(value, inv); return true;
                case "--take-over" when value is "on" or "off": parsed.TakeOver = value == "on"; return true;
                default: return false;
            }
        });
    }
}
