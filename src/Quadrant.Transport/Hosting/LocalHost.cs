using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Quadrant.Transport.Control;

namespace Quadrant.Transport.Hosting;

/// <summary>What a running host agent tells apps on the same PC; the agent rewrites it whenever something changes.</summary>
/// <param name="PairingOpen">New clients can pair.</param>
/// <param name="Pairing">The client pairing now and its PIN, which the app shows.</param>
/// <param name="Client">The client streaming now.</param>
public sealed record HostStatus(
    int ProcessId, string HostName, string Fingerprint, int ControlPort, int MediaPort, bool PairingOpen, PairingAttempt? Pairing, int PairedClients, string? Client);

/// <summary>
/// How an app on this PC finds and steers the host agent: the agent's data directory, the status file it keeps
/// there, and named events (per agent process) that stop it or open pairing.
/// </summary>
public static class LocalHost
{
    public const string AgentProcessName = "Quadrant.Host.Agent";

    private const string StatusFile = "status.json";

    /// <summary>The data directory of an agent started by a user, by hand or from the app.</summary>
    public static string UserDataDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Quadrant", "Host");

    /// <summary>The data directory of the agent the service starts as SYSTEM.</summary>
    public static string MachineDataDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Quadrant", "Host");

    /// <summary>Signalled to stop the agent.</summary>
    public static string StopEventName(int processId) => $@"Local\Quadrant.Host.Stop.{processId}";

    /// <summary>Signalled to open pairing.</summary>
    public static string PairEventName(int processId) => $@"Local\Quadrant.Host.Pair.{processId}";

    public static void WriteStatus(string dataDirectory, HostStatus status)
    {
        var path = Path.Combine(dataDirectory, StatusFile);
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(status, HostStatusJson.Default.HostStatus));
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>The status the agent last wrote, or null when there is none; the agent may have exited since.</summary>
    public static HostStatus? ReadStatus(string dataDirectory)
    {
        try
        {
            // Sharing delete as well lets the agent replace the file while it is read.
            using var file = new FileStream(Path.Combine(dataDirectory, StatusFile), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize(file, HostStatusJson.Default.HostStatus);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static void DeleteStatus(string dataDirectory) => File.Delete(Path.Combine(dataDirectory, StatusFile));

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
internal sealed partial class HostStatusJson : JsonSerializerContext;
