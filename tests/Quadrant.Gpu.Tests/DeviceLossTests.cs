using System.Runtime.InteropServices;
using DirectN;

namespace Quadrant.Gpu.Tests;

public class DeviceLossTests
{
    [Test]
    public async Task Recognizes_device_lost_codes_inside_wrapped_exceptions()
    {
        var removed = new InvalidOperationException("outer", new COMException("removed", unchecked((int)0x887A0005)));

        await Assert.That(DeviceLoss.IsLost(removed)).IsTrue();
        await Assert.That(DeviceLoss.IsLost(new COMException("out of memory", unchecked((int)0x8007000E)))).IsFalse();
    }

    [Test]
    [NotInParallel]
    public async Task A_removed_device_reports_it()
    {
        var adapters = GpuAdapter.EnumerateHardware();
        try
        {
            Skip.When(adapters.Count == 0, "No hardware adapter.");
            using var device = D3D12Device.Create(adapters[0]).Device;
            await Assert.That(DeviceLoss.IsRemoved(device.Object)).IsFalse();

            ((ID3D12Device5)device.Object).RemoveDevice();

            await Assert.That(DeviceLoss.IsRemoved(device.Object)).IsTrue();
        }
        finally
        {
            foreach (var adapter in adapters)
                adapter.Dispose();
        }
    }
}
