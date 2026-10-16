namespace Quadrant.Capture;

/// <param name="Index">Output index on its adapter, as <see cref="DdaCapture"/> takes it.</param>
/// <param name="Name">GDI device name, such as \\.\DISPLAY1.</param>
/// <param name="Left">Left edge in desktop coordinates.</param>
/// <param name="Top">Top edge in desktop coordinates.</param>
/// <param name="Hdr">True when the output runs in an HDR (PQ, BT.2020) colour space.</param>
public readonly record struct DisplayOutput(int Index, string Name, int Left, int Top, int Width, int Height, bool Hdr)
{
    public bool IsPrimary => Left == 0 && Top == 0;

    public override string ToString() =>
        $"{Index}: {Name} {Width}x{Height} at ({Left},{Top}){(IsPrimary ? ", primary" : "")}{(Hdr ? ", HDR" : "")}";
}

/// <summary>Lists the desktop outputs (monitors) attached to an adapter.</summary>
public static class DisplayOutputs
{
    public static List<DisplayOutput> Enumerate(GpuAdapter adapter)
    {
        Functions.CreateDXGIFactory2(0, typeof(IDXGIFactory4).GUID, out var factoryPtr).ThrowOnError();
        using var factory = ComInterop.Wrap<IDXGIFactory4>(factoryPtr);
        factory.Object.EnumAdapterByLuid(adapter.Luid, typeof(IDXGIAdapter).GUID, out var adapterPtr).ThrowOnError();
        using var dxgiAdapter = ComInterop.Wrap<IDXGIAdapter>(adapterPtr);

        var outputs = new List<DisplayOutput>();
        for (uint i = 0; dxgiAdapter.Object.EnumOutputs(i, out var output).IsSuccess; i++)
        {
            using var wrapped = new ComObject<IDXGIOutput>(output);
            var hdr = false;
            DXGI_OUTPUT_DESC desc;
            if (output is IDXGIOutput6 output6 && output6.GetDesc1(out var desc1).IsSuccess)
            {
                desc = new DXGI_OUTPUT_DESC { DeviceName = desc1.DeviceName, DesktopCoordinates = desc1.DesktopCoordinates, AttachedToDesktop = desc1.AttachedToDesktop };
                hdr = desc1.ColorSpace == DXGI_COLOR_SPACE_TYPE.DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020;
            }
            else
            {
                output.GetDesc(out desc).ThrowOnError();
            }

            if (!desc.AttachedToDesktop)
                continue;

            var r = desc.DesktopCoordinates;
            outputs.Add(new DisplayOutput((int)i, desc.DeviceName.ToString().TrimEnd('\0'), r.left, r.top, r.right - r.left, r.bottom - r.top, hdr));
        }

        return outputs;
    }
}
