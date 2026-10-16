using Quadrant.Transport.Hosting;

namespace Quadrant.Transport.Tests;

/// <summary>The status file a host agent keeps for the app on the same PC.</summary>
public class LocalHostTests
{
    [Test]
    public async Task A_status_reads_back_as_written_and_is_gone_once_deleted()
    {
        using var directory = new TemporaryDirectory();
        var status = new HostStatus(1234, "Host", "ABCD", 47600, 47601, "123456", 2, "Laptop");

        LocalHost.WriteStatus(directory.Path, status);
        await Assert.That(LocalHost.ReadStatus(directory.Path)).IsEqualTo(status);

        LocalHost.WriteStatus(directory.Path, status with { Pin = null, Client = null });
        await Assert.That(LocalHost.ReadStatus(directory.Path)?.Pin).IsNull();

        LocalHost.DeleteStatus(directory.Path);
        await Assert.That(LocalHost.ReadStatus(directory.Path)).IsNull();
    }
}
