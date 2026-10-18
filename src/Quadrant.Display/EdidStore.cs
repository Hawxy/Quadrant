using System.Globalization;
using Microsoft.Win32;

namespace Quadrant.Display;

/// <summary>An EDID override: replacement 128-byte blocks by number, and Quadrant's marker when Quadrant wrote it.</summary>
/// <param name="Marker">The mode Quadrant set, such as 3440x1440@120; null for an override someone else wrote, such as CRU.</param>
public sealed record EdidOverride(IReadOnlyDictionary<int, byte[]> Blocks, string? Marker)
{
    public static EdidOverride Quadrant(byte[] block0, string marker) => new(new Dictionary<int, byte[]> { [0] = block0 }, marker);

    /// <summary>Quadrant manages the monitor: a person kept a change Quadrant made, so connecting PCs may change it.</summary>
    public bool IsManaged => Marker is not null;

    public string Description => Marker is { } mode ? $"set by Quadrant to {mode}" : "overridden by another tool, such as CRU";

    public bool SameAs(EdidOverride? other) =>
        other is not null && Marker == other.Marker && Blocks.Count == other.Blocks.Count &&
        Blocks.All(b => other.Blocks.TryGetValue(b.Key, out var o) && o.AsSpan().SequenceEqual(b.Value));
}

/// <summary>A change on trial: what to put back if it is not kept by <paramref name="Deadline"/>.</summary>
/// <param name="Previous">The override before the change, or null when there was none.</param>
public sealed record PendingChange(EdidOverride? Previous, DateTimeOffset Deadline);

/// <summary>Where a monitor's EDID and its override live; one entry per monitor device instance.</summary>
public interface IEdidStore
{
    /// <summary>The EDID the monitor itself reported, or null.</summary>
    byte[]? ReadOriginal(string instanceId);

    EdidOverride? ReadOverride(string instanceId);

    /// <summary>Replaces the override's blocks and marker, or removes them for null. Needs an administrator.</summary>
    void WriteOverride(string instanceId, EdidOverride? value);

    PendingChange? ReadPending(string instanceId);

    void WritePending(string instanceId, PendingChange? pending);

    /// <summary>The monitors that have an override or a pending change.</summary>
    IReadOnlyList<string> Overridden();
}

/// <summary>
/// The registry, where Windows keeps them: under each monitor's hardware key
/// (HKLM\SYSTEM\CurrentControlSet\Enum\{instance}\Device Parameters), the value EDID holds the monitor's own and the
/// subkey EDID_OVERRIDE holds one value per replacement block, named by its number. Quadrant's own values sit beside
/// the blocks; the monitor driver reads only the numbered ones. Values others keep there, such as CRU's, stay.
/// </summary>
public sealed class RegistryEdidStore : IEdidStore
{
    private const string EnumKey = @"SYSTEM\CurrentControlSet\Enum";
    private const string OverrideKey = "EDID_OVERRIDE";
    private const string MarkerValue = "Quadrant";
    private const string PendingValue = "QuadrantPending";
    private const string PreviousPrefix = "QuadrantPrevious";
    private const string PreviousMarkerValue = "QuadrantPreviousMarker";

    public byte[]? ReadOriginal(string instanceId)
    {
        using var parameters = Parameters(instanceId, writable: false);
        return parameters?.GetValue("EDID") as byte[];
    }

    public EdidOverride? ReadOverride(string instanceId)
    {
        using var key = Override(instanceId, writable: false);
        return key is null ? null : ReadValues(key, "", MarkerValue);
    }

    public void WriteOverride(string instanceId, EdidOverride? value)
    {
        using var parameters = Parameters(instanceId, writable: true) ?? throw new InvalidOperationException($"No monitor {instanceId} is known to Windows.");
        using var key = parameters.CreateSubKey(OverrideKey);
        WriteValues(key, "", MarkerValue, value);
        DeleteIfEmpty(parameters, key);
    }

    public PendingChange? ReadPending(string instanceId)
    {
        using var key = Override(instanceId, writable: false);
        if (key?.GetValue(PendingValue) is not long deadline)
            return null;

        return new PendingChange(ReadValues(key, PreviousPrefix, PreviousMarkerValue), DateTimeOffset.FromUnixTimeMilliseconds(deadline));
    }

    public void WritePending(string instanceId, PendingChange? pending)
    {
        using var parameters = Parameters(instanceId, writable: true) ?? throw new InvalidOperationException($"No monitor {instanceId} is known to Windows.");
        using var key = parameters.CreateSubKey(OverrideKey);
        WriteValues(key, PreviousPrefix, PreviousMarkerValue, pending?.Previous);
        if (pending is null)
            key.DeleteValue(PendingValue, throwOnMissingValue: false);
        else
            key.SetValue(PendingValue, pending.Deadline.ToUnixTimeMilliseconds(), RegistryValueKind.QWord);

        DeleteIfEmpty(parameters, key);
    }

    public IReadOnlyList<string> Overridden()
    {
        var found = new List<string>();
        using var displays = Registry.LocalMachine.OpenSubKey($@"{EnumKey}\DISPLAY");
        if (displays is null)
            return found;

        foreach (var hardware in displays.GetSubKeyNames())
        {
            using var hardwareKey = displays.OpenSubKey(hardware);
            if (hardwareKey is null)
                continue;

            foreach (var instance in hardwareKey.GetSubKeyNames())
            {
                using var key = hardwareKey.OpenSubKey($@"{instance}\Device Parameters\{OverrideKey}");
                if (key is not null && key.GetValueNames().Any(n => int.TryParse(n, out _) || n.StartsWith(MarkerValue, StringComparison.Ordinal)))
                    found.Add($@"DISPLAY\{hardware}\{instance}");
            }
        }

        return found;
    }

    /// <summary>Reads the blocks named <paramref name="prefix"/> and a number, and the marker beside them.</summary>
    private static EdidOverride? ReadValues(RegistryKey key, string prefix, string markerName)
    {
        var blocks = new Dictionary<int, byte[]>();
        foreach (var name in key.GetValueNames())
        {
            if (IsBlock(name, prefix, out var number) && key.GetValue(name) is byte[] block)
                blocks[number] = block;
        }

        var marker = key.GetValue(markerName) as string;
        return blocks.Count == 0 && marker is null ? null : new EdidOverride(blocks, marker);
    }

    /// <summary>Replaces what <see cref="ReadValues"/> reads, or removes it for null.</summary>
    private static void WriteValues(RegistryKey key, string prefix, string markerName, EdidOverride? value)
    {
        foreach (var name in key.GetValueNames())
        {
            if (IsBlock(name, prefix, out _) || name == markerName)
                key.DeleteValue(name);
        }

        if (value is null)
            return;

        foreach (var (number, block) in value.Blocks)
            key.SetValue(prefix + number.ToString(CultureInfo.InvariantCulture), block, RegistryValueKind.Binary);

        if (value.Marker is { } marker)
            key.SetValue(markerName, marker, RegistryValueKind.String);
    }

    private static bool IsBlock(string name, string prefix, out int number)
    {
        number = 0;
        return name.StartsWith(prefix, StringComparison.Ordinal) && int.TryParse(name.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }

    /// <summary>Removes EDID_OVERRIDE once nothing is left in it, as it was before any override.</summary>
    private static void DeleteIfEmpty(RegistryKey parameters, RegistryKey key)
    {
        if (key.ValueCount == 0 && key.SubKeyCount == 0)
            parameters.DeleteSubKey(OverrideKey, throwOnMissingSubKey: false);
    }

    private static RegistryKey? Parameters(string instanceId, bool writable) => Registry.LocalMachine.OpenSubKey($@"{EnumKey}\{instanceId}\Device Parameters", writable);

    private static RegistryKey? Override(string instanceId, bool writable) => Registry.LocalMachine.OpenSubKey($@"{EnumKey}\{instanceId}\Device Parameters\{OverrideKey}", writable);
}
