using DirectN;
using DirectN.Extensions.Com;
using Quadrant.Capture;
using Quadrant.Gpu;

namespace Quadrant.Host.Agent;

/// <summary>One monitor the agent can stream, named "adapter:output".</summary>
internal sealed record AgentMonitor(GpuAdapter Adapter, int AdapterIndex, DisplayOutput Output)
{
    public string Id => $"{AdapterIndex}:{Output.Index}";

    public string Label => $"{Id} {Output.Name}";

    /// <summary>Matches "all", an id from <c>list</c>, or the end of a device name such as DISPLAY3.</summary>
    public bool Matches(string selection)
    {
        if (selection == "all")
            return true;

        foreach (var item in selection.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (item == Id || Output.Name.EndsWith(item, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}

/// <summary>The hardware adapters, their monitors, and one D3D12 device per adapter, shared by every stream on it.</summary>
internal sealed class MonitorCatalog : IDisposable
{
    private readonly List<GpuAdapter> _adapters = GpuAdapter.EnumerateHardware();
    private readonly Dictionary<int, IComObject<ID3D12Device>> _devices = [];

    public IReadOnlyList<GpuAdapter> Adapters => _adapters;

    /// <summary>Lists the monitors attached right now.</summary>
    public List<AgentMonitor> Monitors()
    {
        var monitors = new List<AgentMonitor>();
        for (var a = 0; a < _adapters.Count; a++)
        {
            foreach (var output in DisplayOutputs.Enumerate(_adapters[a]))
                monitors.Add(new AgentMonitor(_adapters[a], a, output));
        }

        return monitors;
    }

    public ID3D12Device Device(AgentMonitor monitor)
    {
        if (!_devices.TryGetValue(monitor.AdapterIndex, out var device))
            _devices[monitor.AdapterIndex] = device = D3D12Device.Create(monitor.Adapter).Device;

        return device.Object;
    }

    public void Dispose()
    {
        foreach (var device in _devices.Values)
            device.Dispose();

        foreach (var adapter in _adapters)
            adapter.Dispose();
    }
}
