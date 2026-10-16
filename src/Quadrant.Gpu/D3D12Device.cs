using System.Reflection;

namespace Quadrant.Gpu;

/// <summary>Creates D3D12 devices from the Agility SDK shipped in the application's D3D12 folder.</summary>
public static class D3D12Device
{
    private static readonly string AgilityFolder = Path.Combine(AppContext.BaseDirectory, "D3D12") + Path.DirectorySeparatorChar;

    private static readonly Lazy<(IComObject<ID3D12DeviceFactory>? Factory, HRESULT Result)> AgilityFactory = new(CreateAgilityFactory);

    /// <summary>Enables the Agility SDK debug layer for devices created afterwards. Must be set before the first device is created.</summary>
    public static bool DebugLayer { get; set; }

    /// <summary>Agility SDK version this build ships, taken from the Microsoft.Direct3D.D3D12 package version.</summary>
    public static uint AgilitySdkVersion { get; } = uint.Parse(
        typeof(D3D12Device).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "D3D12AgilitySdkVersion").Value!,
        System.Globalization.CultureInfo.InvariantCulture);

    /// <param name="AgilityResult">Outcome of the Agility SDK device creation; a failure means the device is the OS inbox runtime.</param>
    public readonly record struct Created(IComObject<ID3D12Device> Device, HRESULT AgilityResult)
    {
        public bool UsesAgilitySdk => AgilityResult.IsSuccess;
    }

    /// <param name="allowInboxFallback">Use the OS runtime when the Agility SDK cannot create the device, instead of throwing.</param>
    public static Created Create(GpuAdapter adapter, bool allowInboxFallback = false, D3D_FEATURE_LEVEL minimumFeatureLevel = D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_12_0)
    {
        var (factory, hr) = AgilityFactory.Value;
        if (factory is not null)
        {
            hr = factory.Object.CreateDevice(adapter.Adapter.ToComInstanceNoAddRef(), minimumFeatureLevel, typeof(ID3D12Device).GUID, out var devicePtr);
            if (hr.IsSuccess)
                return new Created(ComInterop.Wrap<ID3D12Device>(devicePtr), hr);
        }

        if (!allowInboxFallback)
            throw new InvalidOperationException($"Agility SDK {AgilitySdkVersion} could not create a device from '{AgilityFolder}': {hr}", hr.GetException());

        return new Created(D3D12Functions.D3D12CreateDevice<ID3D12Device>(adapter.Adapter.Object, minimumFeatureLevel), hr);
    }

    private static (IComObject<ID3D12DeviceFactory>?, HRESULT) CreateAgilityFactory()
    {
        var hr = Functions.D3D12GetInterface(Constants.CLSID_D3D12SDKConfiguration, typeof(ID3D12SDKConfiguration1).GUID, out var configPtr);
        if (hr.IsError)
            return (null, hr);

        using var config = ComInterop.Wrap<ID3D12SDKConfiguration1>(configPtr);
        var path = Marshal.StringToHGlobalAnsi(AgilityFolder);
        try
        {
            hr = config.Object.CreateDeviceFactory(AgilitySdkVersion, new PSTR(path), typeof(ID3D12DeviceFactory).GUID, out var factoryPtr);
            if (hr.IsError)
                return (null, hr);

            var factory = ComInterop.Wrap<ID3D12DeviceFactory>(factoryPtr);
            if (DebugLayer && factory.Object.GetConfigurationInterface(Constants.CLSID_D3D12Debug, typeof(ID3D12Debug).GUID, out var debugPtr).IsSuccess)
            {
                using var debug = ComInterop.Wrap<ID3D12Debug>(debugPtr);
                debug.Object.EnableDebugLayer();
            }

            return (factory, hr);
        }
        finally
        {
            Marshal.FreeHGlobal(path);
        }
    }
}
