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
    /// <summary>Open at the start while no client is paired, until one pairs or the window ends.</summary>
    Auto,

    /// <summary>Open with no time limit; failed attempts still close it.</summary>
    On,

    /// <summary>Opens only when the app or the service asks.</summary>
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

    /// <summary>Shares the clipboard with clients that ask to.</summary>
    public bool Clipboard = true;
    public string HostName = Environment.MachineName;
    public double MaxMbps = 100;
    public double MinMbps = 2;
    public EncoderOptions Encoder = new();

    /// <summary>Seconds into each session after which the GPU devices are removed, to test recovery; 0 for never.</summary>
    public int RemoveDeviceAfter;

    /// <summary>The agent the service starts runs as SYSTEM and keeps its identity on the machine; one started by hand keeps its own.</summary>
    public static bool IsSystem
    {
        get
        {
            using var self = System.Security.Principal.WindowsIdentity.GetCurrent();
            return self.IsSystem;
        }
    }

    public static string DefaultDataDirectory => IsSystem ? LocalHost.MachineDataDirectory : LocalHost.UserDataDirectory;
}

/// <summary>
/// Waits for clients on QUIC and streams to one at a time. The host's identity and its paired clients live in the
/// data directory, with a status file for the app on this PC (see <see cref="LocalHost"/>). Pairing is open when
/// asked for, until the first client pairs, or after the app asks; a client pairing gets a PIN, printed here.
/// </summary>
internal static class ServeCommand
{
    private const string Usage =
        "Options: --port N (control; media uses N+1) --data DIR --pairing auto|on|off --input on|off|log --clipboard on|off --discovery on|off --name NAME --max-mbps N (all streams) --min-mbps N --remove-device-after SECONDS (test) " +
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
        using var screens = new SessionScreens(LocalHost.TakeoverFilePath(options.DataDirectory));
        if (screens.RecoverLeftover() is { } recovered)
            Console.WriteLine(recovered);

        var location = ServeOptions.IsSystem ? StoreLocation.LocalMachine : StoreLocation.CurrentUser;
        using var identity = Identity.LoadOrCreate(Path.Combine(options.DataDirectory, "identity.txt"), options.HostName, location, IdentityRole.Server);
        var clients = new CertificateTrustStore(CertificateTrustStore.HostClients, location);
        var pairing = new PairingWindow();
        pairing.Changed += PrintPairing(pairing);
        if (options.Pairing == PairingMode.On)
            pairing.Open(lifetime: null);
        else if (options.Pairing == PairingMode.Auto && clients.Peers.Count == 0)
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
            await ServeAsync(listener, catalog, media, pairing, options, lifetime, screens, name =>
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
        HostListener listener, MonitorCatalog catalog, MediaSocket media, PairingWindow pairing, ServeOptions options, AgentLifetime lifetime, SessionScreens screens,
        Action<string?> clientChanged)
    {
        HostConnection? next = null;
        while (!lifetime.IsStopping)
        {
            HostConnection connection;
            try
            {
                connection = next ?? await listener.AcceptAsync(lifetime.Token);
                next = null;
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
                using var takenOver = new CancellationTokenSource();
                var turnAway = TurnAwayAsync(listener, connection.ClientFingerprint, takenOver, busy.Token);
                var session = new ClientSession(connection, catalog, media, options, lifetime, screens, takenOver.Token);
                await session.RunAsync();
                await busy.CancelAsync();
                next = await turnAway;

                // A client that dropped may reconnect to its monitors as it left them; one that left gets the screens back now.
                if (session.ClientLeft || lifetime.IsStopping)
                    screens.Release();
                else if (next is null)
                    screens.ReleaseLater();
                clientChanged(null);
            }
        }

        if (next is not null)
            await next.DisposeAsync();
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

    /// <summary>
    /// The host streams to one client at a time; others are told so while a session runs. The same client connecting
    /// again, as it does when it lost the connection before the host noticed, ends the session and is returned to be
    /// served next.
    /// </summary>
    private static async Task<HostConnection?> TurnAwayAsync(HostListener listener, string fingerprint, CancellationTokenSource takeOver, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                var other = await listener.AcceptAsync(cancellationToken);
                if (other.ClientFingerprint == fingerprint)
                {
                    Console.WriteLine($"{other.ClientName} connected again from {other.RemoteEndPoint}; its new connection replaces the session.");
                    await takeOver.CancelAsync();
                    return other;
                }

                await using (other)
                {
                    Console.WriteLine($"Turned away {other.ClientName} ({other.RemoteEndPoint}): another client is connected.");
                    await other.Control.SendErrorAsync("The host is streaming to another client.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            return null;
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
                case "--remove-device-after": parsed.RemoveDeviceAfter = int.Parse(value, inv); return true;
                case "--pairing" when Enum.TryParse<PairingMode>(value, ignoreCase: true, out var mode) && Enum.IsDefined(mode): parsed.Pairing = mode; return true;
                case "--discovery" when value is "on" or "off": parsed.Discovery = value == "on"; return true;
                case "--clipboard" when value is "on" or "off": parsed.Clipboard = value == "on"; return true;
                case "--input" when Enum.TryParse<InputMode>(value, ignoreCase: true, out var input) && Enum.IsDefined(input): parsed.Input = input; return true;
                default: return false;
            }
        });
    }
}
