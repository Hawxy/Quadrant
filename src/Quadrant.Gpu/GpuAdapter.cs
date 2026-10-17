using System.Text;

namespace Quadrant.Gpu;

public enum GpuVendor
{
    Other,
    Nvidia,
    Amd,
    Intel,
    Qualcomm,
}

/// <summary>A hardware D3D12 adapter enumerated through DXCore. Owns its adapter reference.</summary>
public sealed class GpuAdapter : IDisposable
{
    private GpuAdapter(IComObject<IDXCoreAdapter> adapter, string description, DXCoreHardwareID hardwareId, LUID luid, ulong dedicatedVideoMemory)
    {
        Adapter = adapter;
        Description = description;
        VendorId = hardwareId.vendorID;
        DeviceId = hardwareId.deviceID;
        Luid = luid;
        DedicatedVideoMemory = dedicatedVideoMemory;
    }

    /// <summary>The DXCore adapter; D3D12 accepts it wherever an adapter IUnknown is expected.</summary>
    public IComObject<IDXCoreAdapter> Adapter { get; }

    public string Description { get; }

    public uint VendorId { get; }

    public uint DeviceId { get; }

    public LUID Luid { get; }

    public ulong DedicatedVideoMemory { get; }

    public GpuVendor Vendor => VendorId switch
    {
        0x10DE => GpuVendor.Nvidia,
        0x1002 => GpuVendor.Amd,
        0x8086 => GpuVendor.Intel,
        0x5143 or 0x4D4F4351 => GpuVendor.Qualcomm,
        _ => GpuVendor.Other,
    };

    /// <summary>
    /// Enumerates hardware D3D12 graphics adapters, highest performance first. DXCore excludes indirect display
    /// (IddCx) adapters, which DXGI reports as duplicates of their render GPU; software adapters are skipped.
    /// </summary>
    public static unsafe List<GpuAdapter> EnumerateHardware()
    {
        Functions.DXCoreCreateAdapterFactory(typeof(IDXCoreAdapterFactory).GUID, out var factoryPtr).ThrowOnError();
        using var factory = ComInterop.Wrap<IDXCoreAdapterFactory>(factoryPtr);

        factory.Object.CreateAdapterList(1, [Constants.DXCORE_ADAPTER_ATTRIBUTE_D3D12_GRAPHICS], typeof(IDXCoreAdapterList).GUID, out var listPtr).ThrowOnError();
        using var list = ComInterop.Wrap<IDXCoreAdapterList>(listPtr);
        list.Object.Sort(1, [DXCoreAdapterPreference.HighPerformance]).ThrowOnError();

        var adapters = new List<GpuAdapter>();
        var count = list.Object.GetAdapterCount();
        for (uint i = 0; i < count; i++)
        {
            list.Object.GetAdapter(i, typeof(IDXCoreAdapter).GUID, out var adapterPtr).ThrowOnError();
            var adapter = ComInterop.Wrap<IDXCoreAdapter>(adapterPtr);

            byte isHardware = 0;
            adapter.Object.GetProperty(DXCoreAdapterProperty.IsHardware, 1, (nint)(&isHardware)).ThrowOnError();
            if (isHardware == 0)
            {
                adapter.Dispose();
                continue;
            }

            DXCoreHardwareID hardwareId;
            LUID luid;
            ulong dedicatedMemory;
            adapter.Object.GetProperty(DXCoreAdapterProperty.HardwareID, (nuint)sizeof(DXCoreHardwareID), (nint)(&hardwareId)).ThrowOnError();
            adapter.Object.GetProperty(DXCoreAdapterProperty.InstanceLuid, (nuint)sizeof(LUID), (nint)(&luid)).ThrowOnError();
            adapter.Object.GetProperty(DXCoreAdapterProperty.DedicatedAdapterMemory, sizeof(ulong), (nint)(&dedicatedMemory)).ThrowOnError();
            adapters.Add(new GpuAdapter(adapter, ReadDescription(adapter.Object), hardwareId, luid, dedicatedMemory));
        }

        return adapters;
    }

    /// <summary>The highest performance hardware adapter; the others are released.</summary>
    public static GpuAdapter FirstHardware()
    {
        var adapters = EnumerateHardware();
        if (adapters.Count == 0)
            throw new NotSupportedException("This machine has no hardware graphics adapter.");

        foreach (var other in adapters.Skip(1))
            other.Dispose();

        return adapters[0];
    }

    private static unsafe string ReadDescription(IDXCoreAdapter adapter)
    {
        adapter.GetPropertySize(DXCoreAdapterProperty.DriverDescription, out var size).ThrowOnError();
        Span<byte> buffer = stackalloc byte[(int)size];
        fixed (byte* p = buffer)
            adapter.GetProperty(DXCoreAdapterProperty.DriverDescription, size, (nint)p).ThrowOnError();

        return Encoding.UTF8.GetString(buffer.TrimEnd((byte)0));
    }

    public override string ToString() =>
        $"{Description} ({Vendor}, {DedicatedVideoMemory / (1024 * 1024)} MiB, LUID {Luid.HighPart:X8}:{Luid.LowPart:X8})";

    public void Dispose() => Adapter.Dispose();
}
