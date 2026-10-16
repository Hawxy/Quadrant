using System.Globalization;
using Quadrant.Transport.Control;
using Quadrant.Transport.Media;
using Quadrant.Transport.Security;

namespace Quadrant.Host.Agent;

internal sealed class ServeOptions
{
    public int Port = QuicSettings.DefaultPort;
    public string DataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Quadrant", "Host");
    public string Pairing = "auto";
    public string HostName = Environment.MachineName;
    public double MaxMbps = 100;
    public double MinMbps = 2;
    public EncoderOptions Encoder = new();
}

/// <summary>
/// Waits for clients on QUIC and streams to one at a time. The host's identity and its paired clients live in the
/// data directory. Pairing is open (with a PIN printed here) when asked for, or until the first client pairs.
/// </summary>
internal static class ServeCommand
{
    private const string Usage =
        "Options: --port N (control; media uses N+1) --data DIR --pairing auto|on|off --name NAME --max-mbps N (all streams) --min-mbps N " +
        EncoderOptions.Usage + " " + AgentLifetime.Usage;

    public static int Execute(ReadOnlySpan<string> args)
    {
        using var lifetime = new AgentLifetime();
        if (!TryParse(args, lifetime, out var options))
            return 1;

        lifetime.Start();
        return RunAsync(options, lifetime).GetAwaiter().GetResult();
    }

    private static async Task<int> RunAsync(ServeOptions options, AgentLifetime lifetime)
    {
        using var catalog = new MonitorCatalog();
        using var identity = Identity.LoadOrCreate(Path.Combine(options.DataDirectory, "host.pfx"), options.HostName);
        var clients = new TrustStore(Path.Combine(options.DataDirectory, "clients.txt"));
        var pairing = new PairingWindow();
        pairing.PinChanged += pin => Console.WriteLine(pin is null ? "Pairing is closed." : $"Pairing PIN: {pin}");
        if (options.Pairing == "on" || (options.Pairing == "auto" && clients.Peers.Count == 0))
            pairing.Open();

        using var media = new MediaSocket(options.Port + 1);
        await using var listener = await HostListener.StartAsync(new HostListenerOptions(identity, clients, options.HostName, pairing) { Port = options.Port });
        listener.Rejected += (endPoint, reason) => Console.WriteLine($"Turned away {endPoint}: {reason}");
        Console.WriteLine($"Host '{options.HostName}' listening on UDP {listener.LocalEndPoint.Port} (control) and {media.Port} (media).");
        Console.WriteLine($"Host certificate {Identity.Display(identity.Fingerprint)}; {clients.Peers.Count} paired client(s).");

        while (!lifetime.IsStopping)
        {
            HostConnection connection;
            try
            {
                connection = await listener.AcceptAsync(lifetime.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            await using (connection)
            {
                Console.WriteLine($"{connection.ClientName} connected from {connection.RemoteEndPoint}{(connection.Paired ? " and paired" : "")}.");
                if (connection.Paired && options.Pairing != "on")
                    pairing.Close();

                using var busy = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                var turnAway = TurnAwayAsync(listener, busy.Token);
                await new ClientSession(connection, catalog, media, options, lifetime).RunAsync();
                await busy.CancelAsync();
                await turnAway;
            }
        }

        return 0;
    }

    /// <summary>The host streams to one client at a time; others are told so while a session runs.</summary>
    private static async Task TurnAwayAsync(HostListener listener, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await using var other = await listener.AcceptAsync(cancellationToken);
                Console.WriteLine($"Turned away {other.ClientName} ({other.RemoteEndPoint}): another client is connected.");
                await other.Control.SendErrorAsync("The host is streaming to another client.");
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static bool TryParse(ReadOnlySpan<string> args, AgentLifetime lifetime, out ServeOptions options)
    {
        options = new ServeOptions();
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
            if (lifetime.TryParse(name, value) || options.Encoder.TryParse(name, value))
                continue;

            switch (name)
            {
                case "--port": options.Port = int.Parse(value, inv); break;
                case "--data": options.DataDirectory = value; break;
                case "--name": options.HostName = value; break;
                case "--max-mbps": options.MaxMbps = double.Parse(value, inv); break;
                case "--min-mbps": options.MinMbps = double.Parse(value, inv); break;
                case "--pairing" when value is "auto" or "on" or "off": options.Pairing = value; break;
                default:
                    Console.Error.WriteLine($"Unknown option {name} {value}. {Usage}");
                    return false;
            }
        }

        return true;
    }
}
