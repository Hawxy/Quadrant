using System.Diagnostics;
using System.Globalization;
using System.Net.Quic;
using System.Runtime;
using Quadrant.Client;
using Quadrant.Protocol;
using Quadrant.Transport.Control;
using Quadrant.Transport.Discovery;
using Quadrant.Transport.Media;
using Quadrant.Transport.Security;

namespace Quadrant.StreamClient;

/// <summary>
/// A console client for testing: pairs with a host, receives the chosen monitors' streams, prints per-stream
/// statistics every second, and optionally shows each stream in a window with keyboard and mouse going to the host,
/// writes each stream to an IVF file, or drops datagrams on purpose.
/// </summary>
internal static class Program
{
    private const string Usage =
        "Usage: Quadrant.StreamClient connect <host[:port]> [--view] [--monitors all|ids] [--mbps N (all streams)] [--fec N] [--datagram N] " +
        "[--seconds N] [--out DIR] [--drop FRACTION] [--name NAME] [--data DIR]\n" +
        "       Quadrant.StreamClient hosts [--data DIR]\n" +
        "       Quadrant.StreamClient discover [--seconds N]\n" +
        "       Quadrant.StreamClient forget <fingerprint> [--data DIR]";

    private sealed class Options
    {
        public readonly RemoteSessionOptions Session = new() { ShowWindows = false };
        public string? Host;
        public string Monitors = "all";
        public double Seconds;
        public string? OutputDirectory;
    }

    private static int Main(string[] args)
    {
        GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
        if (args.Length == 0 || !TryParse(args.AsSpan(1), out var options))
        {
            Console.Error.WriteLine(Usage);
            return 1;
        }

        var hosts = RemoteSession.PairedHosts(options.Session);
        switch (args[0])
        {
            case "connect" when options.Host is not null:
                return ConnectAsync(options).GetAwaiter().GetResult();
            case "hosts":
                foreach (var host in hosts.Peers)
                    Console.WriteLine($"{host.Name}  {Identity.Display(host.Fingerprint)}  paired {host.Paired:u}");

                return 0;
            case "discover":
                Discover(hosts, TimeSpan.FromSeconds(options.Seconds > 0 ? options.Seconds : 5));
                return 0;
            case "forget" when options.Host is not null:
                return hosts.Remove(options.Host.Replace(" ", "", StringComparison.Ordinal)) ? 0 : 1;
            default:
                Console.Error.WriteLine(Usage);
                return 1;
        }
    }

    /// <summary>Prints the hosts advertising on the local network as they appear.</summary>
    private static void Discover(TrustStore paired, TimeSpan duration)
    {
        using var browser = new HostBrowser();
        browser.Found += host => Console.WriteLine(
            $"{host.Name}  {host.Address}  {(paired.TryGet(host.Fingerprint, out _) ? "paired" : host.PairingOpen ? "ready to pair" : "pairing closed")}  {Identity.Display(host.Fingerprint)}");
        browser.Lost += instance => Console.WriteLine($"Gone: {instance}");
        Thread.Sleep(duration);
    }

    private static async Task<int> ConnectAsync(Options options)
    {
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };

        RemoteSession session;
        try
        {
            session = await RemoteSession.ConnectAsync(options.Host!, options.Session, AskPinAsync, stop.Token);
        }
        catch (Exception e) when (e is ControlProtocolException or QuicException or System.Net.Sockets.SocketException or OperationCanceledException)
        {
            Console.Error.WriteLine($"Cannot connect to {options.Host}: {e.Message}");
            return 1;
        }

        // The time limit counts from the connection, not from typing the PIN.
        if (options.Seconds > 0)
            stop.CancelAfter(TimeSpan.FromSeconds(options.Seconds));

        await using (session)
        {
            Console.WriteLine($"Connected to {session.HostName} at {session.RemoteEndPoint}{(session.Paired ? ", newly paired" : "")}; host certificate {Identity.Display(session.HostFingerprint)}.");
            var chosen = new List<string>();
            var selection = options.Monitors.Split(',', StringSplitOptions.TrimEntries);
            foreach (var monitor in session.Monitors)
            {
                var selected = options.Monitors == "all" || selection.Contains(monitor.Id);
                if (selected)
                    chosen.Add(monitor.Id);

                Console.WriteLine($"  {(selected ? '*' : ' ')} {monitor.Id} {monitor.Name} {monitor.Width}x{monitor.Height} {monitor.RefreshMilliHertz / 1000.0:F0} Hz{(monitor.IsPrimary ? ", primary" : "")}");
            }

            if (options.Session.ShowWindows)
                Console.WriteLine("In a stream window, Ctrl+Alt+Shift+F toggles full screen, +M toggles mouse capture, +O opens the menu, +Q disconnects; Ctrl+Alt+End sends Ctrl+Alt+Del.");

            session.ConnectionChanged += lost => Console.WriteLine(lost is null ? "Reconnected." : $"{lost} Reconnecting...");
            var observer = new Observer(session, options.OutputDirectory);
            var printer = PrintAsync(observer, session, stop.Token);
            try
            {
                var reason = await session.RunAsync(chosen, observer, stop.Token);
                Console.WriteLine(reason);
                return reason.StartsWith("The host", StringComparison.Ordinal) || reason.StartsWith("The connection", StringComparison.Ordinal) ? 2 : 0;
            }
            catch (ControlProtocolException e)
            {
                Console.Error.WriteLine($"The host refused the session: {e.Message}");
                return 2;
            }
            finally
            {
                await stop.CancelAsync();
                await printer;
                observer.PrintTotals(session.Media);
            }
        }
    }

    /// <summary>Keeps each stream's statistics and IVF file.</summary>
    private sealed class Observer(RemoteSession session, string? outputDirectory) : IStreamObserver
    {
        public Dictionary<byte, ReceivedStream> Streams { get; } = [];

        public IVideoFrameSink? OnStreamStarted(StreamStarted started)
        {
            var path = outputDirectory is null ? null : Path.Combine(Directory.CreateDirectory(outputDirectory).FullName, $"stream{started.StreamId}-{started.MonitorId.Replace(':', '-')}.ivf");
            var stream = new ReceivedStream(started, session.Clock, path);
            lock (Streams)
                Streams[started.StreamId] = stream;

            Console.WriteLine($"[#{started.StreamId} {started.MonitorId}] {started.Width}x{started.Height} at {started.RefreshMilliHertz / 1000.0:F2} Hz, {started.BitrateKbps / 1000.0:F1} Mbps{(path is null ? "" : $" -> {path}")}");
            return stream;
        }

        public void OnStreamEnded(byte streamId, string reason) => Console.WriteLine($"[#{streamId}] ended: {reason}");

        public void PrintTotals(ClientMediaChannel? media)
        {
            Console.WriteLine();
            lock (Streams)
            {
                foreach (var stream in Streams.Values)
                {
                    var total = stream.Reassembler?.Total ?? default;
                    Console.WriteLine($"[#{stream.Started.StreamId} {stream.Started.MonitorId}] Total: {stream.Frames} frames, present-to-received p50 {stream.TotalPresentToReceivedP50 / 1000.0:F1} p99 {stream.TotalPresentToReceivedP99 / 1000.0:F1} ms, " +
                        $"{total.Packets} packets ({total.PacketsLost} lost), {total.FramesRepaired} frames repaired, {total.FramesLost} lost, {total.FramesDiscarded} discarded, {total.Recoveries} recoveries");
                    stream.Dispose();
                }
            }

            if (media is { DatagramsDropped: > 0 })
                Console.WriteLine($"Dropped {media.DatagramsDropped} of {media.DatagramsDropped + media.DatagramsReceived} datagrams on purpose.");
        }
    }

    private static async Task PrintAsync(Observer observer, RemoteSession session, CancellationToken cancellationToken)
    {
        var streams = observer.Streams;
        var previous = new Dictionary<byte, Quadrant.Transport.Media.VideoReassembler.Counters>();
        try
        {
            while (true)
            {
                await Task.Delay(1000, cancellationToken);
                lock (streams)
                {
                    foreach (var (id, stream) in streams)
                    {
                        stream.Reassembler ??= session.Media?.Reassembler(id);
                        var total = stream.Reassembler?.Total ?? default;
                        previous.TryGetValue(id, out var last);
                        previous[id] = total;
                        var latest = stream.Latest;
                        var delta = total - last;
                        var network = $"lost {delta.PacketsLost} pkt, repaired {delta.FramesRepaired}, lost {delta.FramesLost}, " +
                            $"discarded {delta.FramesDiscarded}, recoveries {delta.Recoveries}";
                        var line = latest.Timestamp == 0 || Stopwatch.GetElapsedTime(latest.Timestamp) > TimeSpan.FromSeconds(1.5)
                            ? $"idle  {network}"
                            : $"{latest.FramesPerSecond,4:F0} fps {latest.Mbps,6:F1} Mbps  present-to-received p50 {latest.PresentToReceivedP50 / 1000.0:F1} p99 {latest.PresentToReceivedP99 / 1000.0:F1} ms  " +
                              $"encoded-to-received p50 {latest.OutputToReceivedP50 / 1000.0:F2} ms  key {latest.KeyFrames}  {network}";
                        var view = session.Views.FirstOrDefault(v => v.Started.StreamId == id);
                        var shown = view is null ? "" : $"  shown {view.Latest.FramesPerSecond:F0} fps, decode p50 {view.Latest.DecodeP50 / 1000.0:F2} ms, received-to-shown p50 {view.Latest.ReceivedToShownP50 / 1000.0:F2} ms, " +
                            $"present-to-shown p50 {view.Latest.HostPresentToShownP50 / 1000.0:F1} p99 {view.Latest.HostPresentToShownP99 / 1000.0:F1} ms";
                        Console.WriteLine($"[#{id} {stream.Started.MonitorId}] {line}  rtt {session.Clock.RoundTripMicros / 1000.0:F2} ms{shown}");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Reads the PIN the host shows from the console; null at the end of input.</summary>
    private static async Task<int?> AskPinAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Console.Write("The host shows a PIN for this PC. Enter it: ");
            if (await Console.In.ReadLineAsync(cancellationToken) is not { } line)
                return null;

            if (PinPairing.TryParse(line, out var pin))
                return pin;
        }
    }

    private static bool TryParse(ReadOnlySpan<string> args, out Options options)
    {
        options = new Options();
        var inv = CultureInfo.InvariantCulture;
        for (var i = 0; i < args.Length; i++)
        {
            var name = args[i];
            if (!name.StartsWith("--", StringComparison.Ordinal))
            {
                options.Host = name;
                continue;
            }

            if (name == "--view")
            {
                options.Session.ShowWindows = true;
                continue;
            }

            if (i + 1 >= args.Length)
                return false;

            var value = args[++i];
            switch (name)
            {
                case "--monitors": options.Monitors = value; break;
                case "--mbps": options.Session.MaxMbps = double.Parse(value, inv); break;
                case "--fec": options.Session.FecPercent = byte.Parse(value, inv); break;
                case "--datagram": options.Session.MaxDatagram = ushort.Parse(value, inv); break;
                case "--seconds": options.Seconds = double.Parse(value, inv); break;
                case "--out": options.OutputDirectory = value; break;
                case "--drop": options.Session.DropRate = double.Parse(value, inv); break;
                case "--name": options.Session.ClientName = value; break;
                case "--data": options.Session.DataDirectory = value; break;
                default: return false;
            }
        }

        return true;
    }
}
