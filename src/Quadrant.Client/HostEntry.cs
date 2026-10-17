using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Quadrant.Protocol;
using Quadrant.Transport.Discovery;

namespace Quadrant.Client;

/// <summary>A host card on the Connect page: a host this PC paired with, one found on this network, or both.</summary>
public sealed partial class HostEntry
{
    private HostEntry(string name, string status, string statusBrush, string detail, string actionText, bool canConnect)
    {
        Name = name;
        Status = status;
        StatusBrush = (Brush)Application.Current.Resources[statusBrush];
        Detail = detail;
        ActionText = actionText;
        CanConnect = canConnect;
    }

    public string Name { get; }

    public string Status { get; }

    public Brush StatusBrush { get; }

    public string Detail { get; }

    public string ActionText { get; }

    public bool CanConnect { get; }

    internal RecentHost? Recent { get; private init; }

    internal DiscoveredHost? Discovered { get; private init; }

    /// <summary>Where to connect now: the host's address on this network while it is there, else the address the user typed.</summary>
    internal string Address => Discovered?.Address ?? Recent!.Address;

    /// <summary>Equal for two entries that show and act the same.</summary>
    internal string Key => $"{Name}|{Status}|{Detail}|{ActionText}|{CanConnect}|{Recent?.Fingerprint}|{Discovered?.Address}";

    internal static HostEntry Paired(RecentHost host, DiscoveredHost? online) => online is null
        ? new(host.Name, "Paired", "SystemFillColorNeutralBrush", $"{host.Address} · last connected {Ago(host.LastConnected)}", "Connect", true) { Recent = host }
        : new(host.Name, "On this network", "SystemFillColorSuccessBrush", online.Address, "Connect", true) { Recent = host, Discovered = online };

    internal static HostEntry Found(DiscoveredHost host)
    {
        if (host.Version != ControlMessage.ProtocolVersion)
            return new(host.Name, "Runs another version of Quadrant", "SystemFillColorCautionBrush", host.Address, "Pair", false) { Discovered = host };

        return host.PairingOpen
            ? new(host.Name, "Ready to pair", "SystemFillColorAttentionBrush", host.Address, "Pair", true) { Discovered = host }
            : new(host.Name, "Pairing is off on that PC", "SystemFillColorNeutralBrush", host.Address, "Pair", true) { Discovered = host };
    }

    private static string Ago(DateTimeOffset when)
    {
        var days = (DateTime.Today - when.LocalDateTime.Date).Days;
        return days switch
        {
            <= 0 => "today",
            1 => "yesterday",
            < 30 => $"{days} days ago",
            _ => when.LocalDateTime.ToString("d MMM yyyy", CultureInfo.InvariantCulture),
        };
    }
}
