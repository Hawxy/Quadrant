using System.Diagnostics;
using System.Globalization;
using System.Net.Quic;
using System.Runtime;
using Quadrant.Protocol;
using Quadrant.Transport.Control;
using Quadrant.Transport.Media;
using Quadrant.Transport.Security;

namespace Quadrant.StreamClient;

/// <summary>
/// A console client for testing the transport: pairs with a host, receives the chosen monitors' streams, prints
/// per-stream statistics every second, and optionally writes each stream to an IVF file or drops datagrams on purpose.
/// </summary>
internal static class Program
{
    private const string Usage =
        "Usage: Quadrant.StreamClient connect <host[:port]> [--pin NNNNNN] [--monitors all|ids] [--mbps N (all streams)] [--fec N] [--datagram N] " +
        "[--seconds N] [--out DIR] [--drop FRACTION] [--name NAME] [--data DIR]\n" +
        "       Quadrant.StreamClient hosts [--data DIR]\n" +
        "       Quadrant.StreamClient forget <fingerprint> [--data DIR]";

    private sealed class Options
    {
        public string? Host;
        public int? Pin;
        public string Monitors = "all";
        public double Mbps = 100;
        public byte Fec = 10;
        public ushort Datagram = 1400;
        public double Seconds;
        public string? OutputDirectory;
        public double Drop;
        public string Name = Environment.MachineName;
        public string DataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Quadrant", "Client");
    }

    private static int Main(string[] args)
    {
        GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
        if (args.Length == 0 || !TryParse(args.AsSpan(1), out var options))
        {
            Console.Error.WriteLine(Usage);
            return 1;
        }

        var hosts = new TrustStore(Path.Combine(options.DataDirectory, "hosts.txt"));
        switch (args[0])
        {
            case "connect" when options.Host is not null:
                return ConnectAsync(options, hosts).GetAwaiter().GetResult();
            case "hosts":
                foreach (var host in hosts.Peers)
                    Console.WriteLine($"{host.Name}  {Identity.Display(host.Fingerprint)}  paired {host.Paired:u}");

                return 0;
            case "forget" when options.Host is not null:
                return hosts.Remove(options.Host.Replace(" ", "", StringComparison.Ordinal)) ? 0 : 1;
            default:
                Console.Error.WriteLine(Usage);
                return 1;
        }
    }

    private static async Task<int> ConnectAsync(Options options, TrustStore hosts)
    {
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };

        if (options.Seconds > 0)
            stop.CancelAfter(TimeSpan.FromSeconds(options.Seconds));

        using var identity = Identity.LoadOrCreate(Path.Combine(options.DataDirectory, "client.pfx"), options.Name);
        ClientConnection connection;
        try
        {
            connection = await HostConnector.ConnectAsync(options.Host!, identity, hosts, options.Name, options.Pin, stop.Token);
        }
        catch (Exception e) when (e is ControlProtocolException or QuicException or System.Net.Sockets.SocketException)
        {
            Console.Error.WriteLine($"Cannot connect to {options.Host}: {e.Message}");
            return 1;
        }

        await using (connection)
        {
            Console.WriteLine($"Connected to {connection.HostName} at {connection.RemoteEndPoint}{(connection.Paired ? ", newly paired" : "")}; host certificate {Identity.Display(connection.HostFingerprint)}.");
            try
            {
                return await StreamAsync(connection, options, stop);
            }
            catch (ControlProtocolException e)
            {
                Console.Error.WriteLine($"The host refused the session: {e.Message}");
                return 2;
            }
        }
    }

    private static async Task<int> StreamAsync(ClientConnection connection, Options options, CancellationTokenSource stop)
    {
        var control = connection.Control;
        var list = await control.ReceiveAsync<MonitorList>(stop.Token);
        var chosen = new List<string>();
        foreach (var monitor in list.Monitors)
        {
            var selected = options.Monitors == "all" || options.Monitors.Split(',').Contains(monitor.Id);
            if (selected)
                chosen.Add(monitor.Id);

            Console.WriteLine($"  {(selected ? '*' : ' ')} {monitor.Id} {monitor.Name} {monitor.Width}x{monitor.Height} {monitor.RefreshMilliHertz / 1000.0:F0} Hz{(monitor.IsPrimary ? ", primary" : "")}");
        }

        await control.SendAsync(new StartStreams(chosen, (uint)(options.Mbps * 1000), options.Fec, options.Datagram), stop.Token);
        var session = await control.ReceiveAsync<SessionStarted>(stop.Token);
        using var media = new ClientMediaChannel(connection.RemoteEndPoint.Address, session.MediaPort, session.HostToClientKey, session.ClientToHostKey) { DropRate = options.Drop };
        media.Start();

        var clock = new ClockSync();
        var streams = new Dictionary<byte, ReceivedStream>();
        var pinger = PingAsync(control, stop.Token);
        var printer = PrintAsync(streams, media, clock, stop.Token);
        var exitCode = 0;
        try
        {
            while (true)
            {
                var message = await control.ReceiveAsync(stop.Token);
                switch (message)
                {
                    case StreamStarted started:
                        var path = options.OutputDirectory is null ? null : Path.Combine(Directory.CreateDirectory(options.OutputDirectory).FullName, $"stream{started.StreamId}-{started.MonitorId.Replace(':', '-')}.ivf");
                        var stream = new ReceivedStream(started, clock, path);
                        lock (streams)
                            streams[started.StreamId] = stream;

                        stream.Reassembler = media.AddStream(started.StreamId, stream);
                        Console.WriteLine($"[#{started.StreamId} {started.MonitorId}] {started.Width}x{started.Height} at {started.RefreshMilliHertz / 1000.0:F2} Hz, {started.BitrateKbps / 1000.0:F1} Mbps{(path is null ? "" : $" -> {path}")}");
                        break;
                    case StreamEnded ended:
                        media.RemoveStream(ended.StreamId);
                        Console.WriteLine($"[#{ended.StreamId}] ended: {ended.Reason}");
                        break;
                    case Pong pong:
                        clock.OnPong(pong.ClientMicros, pong.HostMicros, WireClock.Now);
                        break;
                    case ErrorMessage error:
                        Console.WriteLine($"The host closed the session: {error.Message}");
                        exitCode = 2;
                        return exitCode;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e) when (e is QuicException or EndOfStreamException or IOException)
        {
            Console.WriteLine($"The connection closed: {e.Message}");
            exitCode = 2;
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(pinger, printer).ContinueWith(_ => { }, TaskScheduler.Default);
            media.Dispose();
            Console.WriteLine();
            lock (streams)
            {
                foreach (var stream in streams.Values)
                {
                    var total = stream.Reassembler?.Total ?? default;
                    Console.WriteLine($"[#{stream.Started.StreamId} {stream.Started.MonitorId}] Total: {stream.Frames} frames, present-to-received p50 {stream.TotalPresentToReceivedP50 / 1000.0:F1} p99 {stream.TotalPresentToReceivedP99 / 1000.0:F1} ms, " +
                        $"{total.Packets} packets ({total.PacketsLost} lost), {total.FramesRepaired} frames repaired, {total.FramesLost} lost, {total.FramesDiscarded} discarded, {total.Recoveries} recoveries");
                    stream.Dispose();
                }
            }

            if (media.DatagramsDropped > 0)
                Console.WriteLine($"Dropped {media.DatagramsDropped} of {media.DatagramsDropped + media.DatagramsReceived} datagrams on purpose.");
        }

        return exitCode;
    }

    /// <summary>Pings quickly until the clock is synced, then twice a second.</summary>
    private static async Task PingAsync(ControlChannel control, CancellationToken cancellationToken)
    {
        try
        {
            for (var sent = 0; !cancellationToken.IsCancellationRequested; sent++)
            {
                await control.SendAsync(new Ping(WireClock.Now), cancellationToken);
                await Task.Delay(sent < ClockSync.Window ? 20 : 500, cancellationToken);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or QuicException or ObjectDisposedException)
        {
        }
    }

    private static async Task PrintAsync(Dictionary<byte, ReceivedStream> streams, ClientMediaChannel media, ClockSync clock, CancellationToken cancellationToken)
    {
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
                        var total = stream.Reassembler?.Total ?? default;
                        previous.TryGetValue(id, out var last);
                        previous[id] = total;
                        var latest = stream.Latest;
                        var network = $"lost {total.PacketsLost - last.PacketsLost} pkt, repaired {total.FramesRepaired - last.FramesRepaired}, lost {total.FramesLost - last.FramesLost}, " +
                            $"discarded {total.FramesDiscarded - last.FramesDiscarded}, recoveries {total.Recoveries - last.Recoveries}";
                        var line = latest.Timestamp == 0 || Stopwatch.GetElapsedTime(latest.Timestamp) > TimeSpan.FromSeconds(1.5)
                            ? $"idle  {network}"
                            : $"{latest.FramesPerSecond,4:F0} fps {latest.Mbps,6:F1} Mbps  present-to-received p50 {latest.PresentToReceivedP50 / 1000.0:F1} p99 {latest.PresentToReceivedP99 / 1000.0:F1} ms  " +
                              $"encoded-to-received p50 {latest.OutputToReceivedP50 / 1000.0:F2} ms  key {latest.KeyFrames}  {network}";
                        Console.WriteLine($"[#{id} {stream.Started.MonitorId}] {line}  rtt {clock.RoundTripMicros / 1000.0:F2} ms");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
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

            if (i + 1 >= args.Length)
                return false;

            var value = args[++i];
            switch (name)
            {
                case "--pin" when PinPairing.TryParse(value, out var pin): options.Pin = pin; break;
                case "--monitors": options.Monitors = value; break;
                case "--mbps": options.Mbps = double.Parse(value, inv); break;
                case "--fec": options.Fec = byte.Parse(value, inv); break;
                case "--datagram": options.Datagram = ushort.Parse(value, inv); break;
                case "--seconds": options.Seconds = double.Parse(value, inv); break;
                case "--out": options.OutputDirectory = value; break;
                case "--drop": options.Drop = double.Parse(value, inv); break;
                case "--name": options.Name = value; break;
                case "--data": options.DataDirectory = value; break;
                default: return false;
            }
        }

        return true;
    }
}
