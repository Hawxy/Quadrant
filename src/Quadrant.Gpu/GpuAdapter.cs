namespace Quadrant.Gpu;

/// <summary>A hardware DXGI adapter. Owns its adapter reference.</summary>
public sealed class GpuAdapter : IDisposable
{
    private const uint DxgiErrorNotFound = 0x887A0002;
    private const uint MicrosoftVendorId = 0x1414;
    private const uint BasicRenderDriverDeviceId = 0x8C;

    private GpuAdapter(IComObject<IDXGIAdapter1> adapter, in DXGI_ADAPTER_DESC1 desc)
    {
        Adapter = adapter;
        var description = desc.Description;
        Description = ((ReadOnlySpan<char>)description).TrimEnd('\0').ToString();
        VendorId = desc.VendorId;
        DeviceId = desc.DeviceId;
        Luid = desc.AdapterLuid;
        DedicatedVideoMemory = desc.DedicatedVideoMemory;
    }

    public IComObject<IDXGIAdapter1> Adapter { get; }

    public string Description { get; }

    public uint VendorId { get; }

    public uint DeviceId { get; }

    public LUID Luid { get; }

    public nuint DedicatedVideoMemory { get; }

    public string Vendor => VendorId switch
    {
        0x10DE => "NVIDIA",
        0x1002 => "AMD",
        0x8086 => "Intel",
        0x5143 or 0x4D4F4351 => "Qualcomm",
        _ => $"0x{VendorId:X4}",
    };

    /// <summary>Enumerates hardware adapters, highest performance first.</summary>
    public static List<GpuAdapter> EnumerateHardware()
    {
        Functions.CreateDXGIFactory2(0, typeof(IDXGIFactory6).GUID, out var factoryPtr).ThrowOnError();
        using var factory = ComInterop.Wrap<IDXGIFactory6>(factoryPtr);

        var adapters = new List<GpuAdapter>();
        for (uint i = 0; ; i++)
        {
            var hr = factory.Object.EnumAdapterByGpuPreference(i, DXGI_GPU_PREFERENCE.DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE, typeof(IDXGIAdapter1).GUID, out var adapterPtr);
            if (hr.UValue == DxgiErrorNotFound)
                break;

            hr.ThrowOnError();
            var adapter = ComInterop.Wrap<IDXGIAdapter1>(adapterPtr);
            adapter.Object.GetDesc1(out var desc).ThrowOnError();
            if ((desc.Flags & (uint)DXGI_ADAPTER_FLAG.DXGI_ADAPTER_FLAG_SOFTWARE) != 0 ||
                (desc.VendorId == MicrosoftVendorId && desc.DeviceId == BasicRenderDriverDeviceId))
            {
                adapter.Dispose();
                continue;
            }

            adapters.Add(new GpuAdapter(adapter, desc));
        }

        return adapters;
    }

    public override string ToString() =>
        $"{Description} ({Vendor}, {DedicatedVideoMemory / (1024 * 1024)} MiB, LUID {Luid.HighPart:X8}:{Luid.LowPart:X8})";

    public void Dispose() => Adapter.Dispose();
}
