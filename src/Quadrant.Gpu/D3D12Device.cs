namespace Quadrant.Gpu;

/// <summary>Creates D3D12 devices, preferring the Agility SDK shipped in the application's D3D12 folder.</summary>
public static class D3D12Device
{
    private const string AgilityRelativePath = ".\\D3D12\\";

    /// <param name="UsesAgilitySdk">True when the device came from the bundled Agility SDK rather than the OS runtime.</param>
    public readonly record struct Created(IComObject<ID3D12Device> Device, bool UsesAgilitySdk);

    public static Created Create(GpuAdapter adapter, D3D_FEATURE_LEVEL minimumFeatureLevel = D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_12_0)
    {
        var adapterPtr = ComInterop.Pointer(adapter.Adapter.Object);
        if (TryCreateWithAgility(adapterPtr, minimumFeatureLevel, out var device))
            return new Created(device, true);

        Functions.D3D12CreateDevice(adapterPtr, minimumFeatureLevel, typeof(ID3D12Device).GUID, out var devicePtr).ThrowOnError();
        return new Created(ComInterop.Wrap<ID3D12Device>(devicePtr), false);
    }

    private static bool TryCreateWithAgility(nint adapterPtr, D3D_FEATURE_LEVEL featureLevel, out IComObject<ID3D12Device> device)
    {
        device = null!;
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "D3D12", "D3D12Core.dll")))
            return false;

        if (Functions.D3D12GetInterface(Constants.CLSID_D3D12SDKConfiguration, typeof(ID3D12SDKConfiguration1).GUID, out var configPtr).IsError)
            return false;

        using var config = ComInterop.Wrap<ID3D12SDKConfiguration1>(configPtr);
        var path = Marshal.StringToHGlobalAnsi(AgilityRelativePath);
        try
        {
            if (config.Object.CreateDeviceFactory(Constants.D3D12_SDK_VERSION, new PSTR(path), typeof(ID3D12DeviceFactory).GUID, out var factoryPtr).IsError)
                return false;

            using var factory = ComInterop.Wrap<ID3D12DeviceFactory>(factoryPtr);
            if (factory.Object.CreateDevice(adapterPtr, featureLevel, typeof(ID3D12Device).GUID, out var devicePtr).IsError)
                return false;

            device = ComInterop.Wrap<ID3D12Device>(devicePtr);
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(path);
        }
    }
}
