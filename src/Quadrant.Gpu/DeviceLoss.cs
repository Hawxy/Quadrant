namespace Quadrant.Gpu;

/// <summary>Recognizes a GPU device that is gone (a driver reset, update or crash), which only a new device recovers from.</summary>
public static class DeviceLoss
{
    /// <summary>DXGI_ERROR_DEVICE_REMOVED, _DEVICE_HUNG, _DEVICE_RESET, _DRIVER_INTERNAL_ERROR, or D3DDDIERR_DEVICEREMOVED.</summary>
    public static bool IsLost(int hr) => unchecked((uint)hr) is 0x887A0005 or 0x887A0006 or 0x887A0007 or 0x887A0020 or 0x88760870;

    /// <summary>True when the exception, or one it wraps, carries a device-lost HRESULT.</summary>
    public static bool IsLost(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
        {
            if (IsLost(e.HResult))
                return true;
        }

        return false;
    }

    public static bool IsRemoved(ID3D12Device device) => device.GetDeviceRemovedReason().IsError;

    public static bool IsRemoved(ID3D11Device device) => device.GetDeviceRemovedReason().IsError;
}
