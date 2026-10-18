using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Serialization;
using Quadrant.Core.IO;
using Quadrant.Transport.Control;
using Quadrant.Transport.Security;

namespace Quadrant.Transport.Hosting;

/// <summary>What a running host agent tells apps on the same PC; the agent rewrites it whenever something changes.</summary>
/// <param name="PairingOpen">New clients can pair.</param>
/// <param name="Pairing">The client pairing now and its PIN, which the app shows.</param>
/// <param name="Client">The client streaming now.</param>
public sealed record HostStatus(
    int ProcessId, string HostName, string Fingerprint, int ControlPort, int MediaPort, bool PairingOpen, PairingAttempt? Pairing, int PairedClients, string? Client);

/// <summary>What the person at the host chose for sessions; the agent reads it as each session starts.</summary>
/// <param name="TurnOffOtherScreens">While a session streams some monitors, the host's other screens turn off and their windows move onto the streamed ones.</param>
public sealed record HostPreferences(bool TurnOffOtherScreens = true);

/// <summary>
/// How an app on this PC finds and steers the host agent: the agent's data directory, the status file it keeps
/// there, and named events (per agent process) that stop it or open pairing.
/// </summary>
public static class LocalHost
{
    public const string AgentProcessName = "Quadrant.Host.Agent";

    public const string AgentExecutable = AgentProcessName + ".exe";

    private const string StatusFile = "status.json";
    private const string PreferencesFile = "preferences.json";
    private const string TakeoverFile = "takeover.json";

    /// <summary>The data directory of an agent started by a user, by hand or from the app.</summary>
    public static string UserDataDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Quadrant", "Host");

    /// <summary>The data directory of the agent the service starts as SYSTEM.</summary>
    public static string MachineDataDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Quadrant", "Host");

    /// <summary>Signalled to stop the agent.</summary>
    public static string StopEventName(int processId) => $@"Local\Quadrant.Host.Stop.{processId}";

    /// <summary>Signalled to open pairing.</summary>
    public static string PairEventName(int processId) => $@"Local\Quadrant.Host.Pair.{processId}";

    public static void WriteStatus(string dataDirectory, HostStatus status) =>
        JsonFile.Save(Path.Combine(dataDirectory, StatusFile), status, HostStatusJson.Default.HostStatus);

    /// <summary>The status the agent last wrote, or null when there is none; the agent may have exited since.</summary>
    public static HostStatus? ReadStatus(string dataDirectory) => JsonFile.Load(Path.Combine(dataDirectory, StatusFile), HostStatusJson.Default.HostStatus);

    public static void DeleteStatus(string dataDirectory) => File.Delete(Path.Combine(dataDirectory, StatusFile));

    public static HostPreferences ReadPreferences(string dataDirectory) =>
        JsonFile.Load(Path.Combine(dataDirectory, PreferencesFile), HostStatusJson.Default.HostPreferences) ?? new HostPreferences();

    public static void WritePreferences(string dataDirectory, HostPreferences preferences) =>
        JsonFile.Save(Path.Combine(SecureDirectory.Prepare(dataDirectory), PreferencesFile), preferences, HostStatusJson.Default.HostPreferences);

    /// <summary>Where the agent keeps the display layout from before a session turned screens off, until it is restored.</summary>
    public static string TakeoverFilePath(string dataDirectory) => Path.Combine(dataDirectory, TakeoverFile);

    /// <summary>Why an agent that was not asked to stop exited: the last line of its log, or its exit code.</summary>
    public static string ExitReason(string logFile, int exitCode) =>
        LastLogLine(logFile) is { } line ? $"The host exited: {line}" : $"The host exited with code {exitCode}.";

    /// <summary>The last line of a log that is not part of a stack trace; only the log's end is read, since agents log every second.</summary>
    private static string? LastLogLine(string logFile)
    {
        const int Tail = 16 * 1024;
        try
        {
            using var file = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            file.Seek(Math.Max(0, file.Length - Tail), SeekOrigin.Begin);
            using var reader = new StreamReader(file);
            return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault(l => !l.StartsWith("at ", StringComparison.Ordinal) && !l.StartsWith("---", StringComparison.Ordinal));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// This PC's IPv4 addresses that another PC could connect to, with their adapter's name. Adapters with a default
    /// gateway (usually the local network) come first; link-local addresses are left out.
    /// </summary>
    public static IReadOnlyList<(IPAddress Address, string Adapter)> Addresses()
    {
        var found = new List<(IPAddress Address, string Adapter, bool Gateway)>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;

            var properties = adapter.GetIPProperties();
            var gateway = properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
            foreach (var unicast in properties.UnicastAddresses)
            {
                var address = unicast.Address;
                if (address.AddressFamily == AddressFamily.InterNetwork && address.GetAddressBytes() is not [169, 254, ..])
                    found.Add((address, adapter.Name, gateway));
            }
        }

        return [.. found.OrderByDescending(f => f.Gateway).Select(f => (f.Address, f.Adapter))];
    }
}

[JsonSerializable(typeof(HostStatus))]
[JsonSerializable(typeof(HostPreferences))]
internal sealed partial class HostStatusJson : JsonSerializerContext;
