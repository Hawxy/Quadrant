using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using Quadrant.Transport.Control;
using Quadrant.Transport.Discovery;
using Quadrant.Transport.Hosting;
using Quadrant.Transport.Media;
using Quadrant.Transport.Security;

namespace Quadrant.Host.Agent;

internal enum PairingMode
{
    /// <summary>Open until the first client pairs.</summary>
    Auto,
    On,
    Off,
}

internal enum InputMode
{
    On,
    Off,

    /// <summary>Print the client's input instead of injecting it, for testing against the host's own desktop.</summary>
    Log,
}

internal sealed class ServeOptions
{
    public int Port = QuicSettings.DefaultPort;
    public string DataDirectory = DefaultDataDirectory;
    public PairingMode Pairing = PairingMode.Auto;
    public InputMode Input = InputMode.On;
    public bool Discovery = true;
    public string HostName = Environment.MachineName;
    public double MaxMbps = 100;
    public double MinMbps = 2;
    public EncoderOptions Encoder = new();

    /// <summary>The agent the service starts runs as SYSTEM and keeps its identity on the machine; one started by hand keeps its own.</summary>
    public static bool IsSystem
    {
        get
        {
            using var self = System.Security.Principal.WindowsIdentity.GetCurrent();
            return self.IsSystem;
        }
    }

    private static string DefaultDataDirectory => IsSystem ? LocalHost.MachineDataDirectory : LocalHost.UserDataDirectory;
}

/// <summary>
/// Waits for clients on QUIC and streams to one at a time. The host's identity and its paired clients live in the
/// data directory, with a status file for the app on this PC (see <see cref="LocalHost"/>). Pairing is open when
/// asked for, until the first client pairs, or after the app asks; a client pairing gets a PIN, printed here.
/// </summary>
internal static class ServeCommand
{
    private const string Usage =
        "Options: --port N (control; media uses N+1) --data DIR --pairing auto|on|off --input on|off|log --discovery on|off --name NAME --max-mbps N (all streams) --min-mbps N " +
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
        SecureDirectory.Prepare(options.DataDirectory);
        using var identity = Identity.LoadOrCreate(
            Path.Combine(options.DataDirectory, "identity.txt"), options.HostName, ServeOptions.IsSystem ? StoreLocation.LocalMachine : StoreLocation.CurrentUser, IdentityRole.Server);
        var clients = new TrustStore(Path.Combine(options.DataDirectory, "clients.txt"));
        var pairing = new PairingWindow();
        pairing.Changed += PrintPairing(pairing);
        if (options.Pairing == PairingMode.On || (options.Pairing == PairingMode.Auto && clients.Peers.Count == 0))
            pairing.Open();

        using var media = new MediaSocket(options.Port + 1);
        await using var listener = await HostListener.StartAsync(new HostListenerOptions(identity, clients, options.HostName, pairing) { Port = options.Port });
        listener.Rejected += (endPoint, reason) => Console.WriteLine($"Turned away {endPoint}: {reason}");
        var port = listener.LocalEndPoint.Port;
        Console.WriteLine($"Host '{options.HostName}' listening on UDP {port} (control) and {media.Port} (media).");
        foreach (var (address, adapter) in LocalHost.Addresses())
            Console.WriteLine($"  Reachable at {address}{(port == QuicSettings.DefaultPort ? "" : $":{port}")} ({adapter})");

        using var advertiser = options.Discovery ? Advertise(options.HostName, identity.Fingerprint, (ushort)port, pairing) : null;
        Console.WriteLine($"Host certificate {Identity.Display(identity.Fingerprint)} (key in {identity.KeyProvider}); {clients.Peers.Count} paired client(s).");

        string? client = null;
        var statusLock = new Lock();
        void Publish()
        {
            lock (statusLock)
            {
                try
                {
                    LocalHost.WriteStatus(options.DataDirectory, new HostStatus(
                        Environment.ProcessId, options.HostName, identity.Fingerprint, port, media.Port, pairing.IsOpen, pairing.Attempt, clients.Peers.Count, client));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Console.WriteLine($"Could not update the status file: {e.Message}");
                }
            }
        }

        pairing.Changed += Publish;
        lifetime.PairRequested += () =>
        {
            Console.WriteLine("The app asked to open pairing.");
            pairing.Open();
        };
        Publish();
        try
        {
            await ServeAsync(listener, catalog, media, pairing, options, lifetime, name =>
            {
                client = name;
                Publish();
            });
        }
        finally
        {
            LocalHost.DeleteStatus(options.DataDirectory);
        }

        return 0;
    }

    /// <param name="clientChanged">The connected client's name, or null once it leaves.</param>
    private static async Task ServeAsync(
        HostListener listener, MonitorCatalog catalog, MediaSocket media, PairingWindow pairing, ServeOptions options, AgentLifetime lifetime, Action<string?> clientChanged)
    {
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
                if (connection.Paired && options.Pairing != PairingMode.On)
                    pairing.Close();

                clientChanged(connection.ClientName);
                using var busy = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                var turnAway = TurnAwayAsync(listener, busy.Token);
                await new ClientSession(connection, catalog, media, options, lifetime).RunAsync();
                await busy.CancelAsync();
                await turnAway;
                clientChanged(null);
            }
        }
    }

    /// <summary>Prints when pairing opens or closes, and each attempt's PIN.</summary>
    private static Action PrintPairing(PairingWindow pairing)
    {
        var printLock = new Lock();
        var open = false;
        PairingAttempt? attempt = null;
        return () =>
        {
            lock (printLock)
            {
                var now = pairing.IsOpen;
                if (now != open)
                {
                    open = now;
                    Console.WriteLine(open ? "Pairing is open: a new PC can connect, and gets a PIN to enter." : "Pairing is closed.");
                }

                var current = pairing.Attempt;
                if (current is not null && current != attempt)
                    Console.WriteLine($"{current.ClientName} wants to pair. PIN: {current.Pin}");

                attempt = current;
            }
        };
    }

    /// <summary>Advertises the host on the local network, again whenever pairing opens or closes.</summary>
    private static HostAdvertiser? Advertise(string hostName, string fingerprint, ushort port, PairingWindow pairing)
    {
        var advertiser = new HostAdvertiser();
        advertiser.Failed += error => Console.WriteLine($"Local network discovery failed (error {error}); clients can still connect by address.");
        var open = pairing.IsOpen;
        try
        {
            advertiser.Advertise(hostName, fingerprint, port, open);
        }
        catch (Win32Exception e)
        {
            Console.WriteLine($"Local network discovery is unavailable: {e.Message}");
            advertiser.Dispose();
            return null;
        }

        pairing.Changed += () =>
        {
            var now = pairing.IsOpen;
            if (now == open)
                return;

            open = now;
            try
            {
                advertiser.Advertise(hostName, fingerprint, port, open);
            }
            catch (Win32Exception e)
            {
                Console.WriteLine($"Could not update the local network advertisement: {e.Message}");
            }
        };

        return advertiser;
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
        var parsed = options = new ServeOptions();
        var inv = CultureInfo.InvariantCulture;
        return lifetime.TryParse(args, parsed.Encoder, Usage, (name, value) =>
        {
            switch (name)
            {
                case "--port": parsed.Port = int.Parse(value, inv); return true;
                case "--data": parsed.DataDirectory = value; return true;
                case "--name": parsed.HostName = value; return true;
                case "--max-mbps": parsed.MaxMbps = double.Parse(value, inv); return true;
                case "--min-mbps": parsed.MinMbps = double.Parse(value, inv); return true;
                case "--pairing" when Enum.TryParse<PairingMode>(value, ignoreCase: true, out var mode) && Enum.IsDefined(mode): parsed.Pairing = mode; return true;
                case "--discovery" when value is "on" or "off": parsed.Discovery = value == "on"; return true;
                case "--input" when Enum.TryParse<InputMode>(value, ignoreCase: true, out var input) && Enum.IsDefined(input): parsed.Input = input; return true;
                default: return false;
            }
        });
    }
}
