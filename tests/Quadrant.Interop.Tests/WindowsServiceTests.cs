namespace Quadrant.Interop.Tests;

public class WindowsServiceTests
{
    [Test]
    public async Task Finds_a_running_service_and_its_process()
    {
        // The event log service runs on every Windows PC.
        var info = WindowsService.Query("EventLog");

        await Assert.That(info.State).IsEqualTo(ServiceState.Running);
        await Assert.That(info.ProcessId).IsGreaterThan(0);
    }

    [Test]
    public async Task Reports_a_service_that_is_not_installed()
    {
        var info = WindowsService.Query("Quadrant.NoSuchService");

        await Assert.That(info).IsEqualTo(new ServiceInfo(ServiceState.NotInstalled, 0));
    }
}
