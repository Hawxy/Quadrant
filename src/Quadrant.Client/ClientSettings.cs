using System.Text.Json;
using System.Text.Json.Serialization;

namespace Quadrant.Client;

/// <summary>A host this client connected to, by the address the user typed.</summary>
internal sealed class RecentHost
{
    public string Address { get; set; } = "";

    public string Name { get; set; } = "";

    public string Fingerprint { get; set; } = "";

    public DateTimeOffset LastConnected { get; set; }
}

/// <summary>The shell's settings and recent hosts, kept as JSON next to the client's certificate.</summary>
internal sealed class ClientSettings
{
    private static readonly RemoteSessionOptions Defaults = new();

    public string ClientName { get; set; } = Defaults.ClientName;

    public double MaxMbps { get; set; } = Defaults.MaxMbps;

    public byte FecPercent { get; set; } = Defaults.FecPercent;

    public List<RecentHost> Hosts { get; set; } = [];

    /// <summary>This PC hosts: the shell starts the agent whenever it opens and finds the agent stopped.</summary>
    public bool Hosting { get; set; }

    /// <summary>The host agent to start, when it is not in the Host folder next to the app.</summary>
    public string? AgentPath { get; set; }

    private static string FilePath => Path.Combine(RemoteSessionOptions.DefaultDataDirectory, "settings.json");

    public static ClientSettings Load()
    {
        try
        {
            using var file = File.OpenRead(FilePath);
            return JsonSerializer.Deserialize(file, SettingsJson.Default.ClientSettings) ?? new ClientSettings();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return new ClientSettings();
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temporary = FilePath + ".tmp";
        using (var file = File.Create(temporary))
            JsonSerializer.Serialize(file, this, SettingsJson.Default.ClientSettings);

        File.Move(temporary, FilePath, overwrite: true);
    }

    /// <summary>Puts a host first in the recent list, replacing an older entry for the same address or certificate.</summary>
    public void Remember(string address, string name, string fingerprint)
    {
        Hosts.RemoveAll(h => string.Equals(h.Address, address, StringComparison.OrdinalIgnoreCase) || h.Fingerprint == fingerprint);
        Hosts.Insert(0, new RecentHost { Address = address, Name = name, Fingerprint = fingerprint, LastConnected = DateTimeOffset.Now });
    }
}

[JsonSerializable(typeof(ClientSettings))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal sealed partial class SettingsJson : JsonSerializerContext;
