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

    /// <summary>Whether both are the same monitor, by device name; ids change when monitors come and go.</summary>
    public bool IsSame(AgentMonitor other) => Output.Name == other.Output.Name;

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

/// <summary>
/// The hardware adapters, their monitors, and one D3D12 device per adapter, shared by every stream on it. After a GPU
/// device loss <see cref="Reset"/> enumerates everything again; monitors listed before it must not be used after it.
/// </summary>
internal sealed class MonitorCatalog : IDisposable
{
    private readonly Dictionary<int, IComObject<ID3D12Device>> _devices = [];
    private List<GpuAdapter> _adapters = GpuAdapter.EnumerateHardware();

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

    /// <summary>The monitor as it is attached now, or null once it is not.</summary>
    public AgentMonitor? Find(AgentMonitor monitor) => Monitors().Find(monitor.IsSame);

    public ID3D12Device Device(AgentMonitor monitor)
    {
        if (!_devices.TryGetValue(monitor.AdapterIndex, out var device))
            _devices[monitor.AdapterIndex] = device = D3D12Device.Create(monitor.Adapter).Device;

        return device.Object;
    }

    /// <summary>Releases the devices and adapters and enumerates the adapters again, as a lost device needs.</summary>
    public void Reset()
    {
        Release();
        _adapters = GpuAdapter.EnumerateHardware();
    }

    /// <summary>Removes every device the catalog created, as a driver reset would; for testing recovery.</summary>
    public void RemoveDevices()
    {
        foreach (var device in _devices.Values)
            ((ID3D12Device5)device.Object).RemoveDevice();
    }

    private void Release()
    {
        foreach (var device in _devices.Values)
            device.Dispose();

        _devices.Clear();
        foreach (var adapter in _adapters)
            adapter.Dispose();

        _adapters = [];
    }

    public void Dispose() => Release();
}
