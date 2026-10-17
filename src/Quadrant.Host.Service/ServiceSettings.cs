using System.Text.Json.Serialization;
using Quadrant.Core.IO;
using Quadrant.Transport.Hosting;
using Quadrant.Transport.Security;

namespace Quadrant.Host.Service;

/// <summary>What the app at the console chose, kept in the service's data folder so it survives restarts and updates.</summary>
internal sealed class ServiceSettings
{
    /// <summary>Other PCs may connect. Off until the app turns it on.</summary>
    public bool Hosting { get; set; }

    private static string FilePath => Path.Combine(HostService.DataDirectory, "settings.json");

    public static ServiceSettings Load() => JsonFile.Load(FilePath, ServiceSettingsJson.Default.ServiceSettings) ?? new ServiceSettings();

    public void Save()
    {
        SecureDirectory.Prepare(HostService.DataDirectory);
        JsonFile.Save(FilePath, this, ServiceSettingsJson.Default.ServiceSettings);
    }
}

[JsonSerializable(typeof(ServiceSettings))]
internal sealed partial class ServiceSettingsJson : JsonSerializerContext;
