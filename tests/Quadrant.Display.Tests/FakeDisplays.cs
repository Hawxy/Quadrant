namespace Quadrant.Display.Tests;

/// <summary>The registry's EDIDs and overrides, in memory.</summary>
internal sealed class FakeEdidStore : IEdidStore
{
    public Dictionary<string, byte[]> Originals { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, EdidOverride> Overrides { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, PendingChange> Pending { get; } = new(StringComparer.OrdinalIgnoreCase);

    public int Writes { get; private set; }

    public byte[]? ReadOriginal(string instanceId) => Originals.GetValueOrDefault(instanceId);

    public EdidOverride? ReadOverride(string instanceId) => Overrides.GetValueOrDefault(instanceId);

    public void WriteOverride(string instanceId, EdidOverride? value)
    {
        Writes++;
        if (value is null)
            Overrides.Remove(instanceId);
        else
            Overrides[instanceId] = value;
    }

    public PendingChange? ReadPending(string instanceId) => Pending.GetValueOrDefault(instanceId);

    public void WritePending(string instanceId, PendingChange? pending)
    {
        if (pending is null)
            Pending.Remove(instanceId);
        else
            Pending[instanceId] = pending;
    }

    public IReadOnlyList<string> Overridden() => [.. Overrides.Keys.Union(Pending.Keys, StringComparer.OrdinalIgnoreCase)];
}

/// <summary>
/// Monitors that, when restarted, take the mode of the first detailed timing in their override, or in their own EDID.
/// A monitor in <see cref="IgnoresOverrides"/> keeps its own, as a driver that ignores the override would.
/// </summary>
internal sealed class FakeDisplayDriver(FakeEdidStore store) : IDisplayDriver
{
    public List<DisplayTarget> Displays { get; } = [];

    public HashSet<string> IgnoresOverrides { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<(string[] InstanceIds, RestartScope Scope)> Restarts { get; } = [];

    public IReadOnlyList<DisplayTarget> Targets(bool activeOnly) => activeOnly ? [.. Displays.Where(d => d.Active)] : Displays;

    public void Restart(IReadOnlyCollection<string> instanceIds, RestartScope scope)
    {
        Restarts.Add(([.. instanceIds], scope));
        foreach (var id in instanceIds)
        {
            var index = Displays.FindIndex(d => string.Equals(d.InstanceId, id, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                continue;

            var edid = !IgnoresOverrides.Contains(id) && store.ReadOverride(id)?.Blocks.GetValueOrDefault(0) is { } block ? block : store.ReadOriginal(id)!;
            var timing = Edid.Parse(edid).Preferred!.Value;
            Displays[index] = Displays[index] with { Width = timing.HorizontalActive, Height = timing.VerticalActive, RefreshMilliHertz = timing.RefreshMilliHertz };
        }
    }

    /// <summary>Adds a monitor with its own 4K60 EDID.</summary>
    public DisplayTarget Add(string instanceId, OutputTechnology technology = OutputTechnology.DisplayPort, int left = 0, string name = "Plug")
    {
        var timing = CvtTiming.ReducedBlankingV2(3840, 2160, 60);
        store.Originals[instanceId] = EdidBuilder.Build(new EdidIdentity(EdidIdentity.PackManufacturer("ABC"), 0x1234, 7, 1, 30), name, timing);
        var display = new DisplayTarget($@"\\.\DISPLAY{Displays.Count + 1}", name, instanceId, technology, true, 3840, 2160, timing.RefreshMilliHertz, left, 0);
        Displays.Add(display);
        return display;
    }
}
