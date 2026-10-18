using Quadrant.Client.Updates;
using Quadrant.Transport.Tests;

namespace Quadrant.Client.Tests;

public class ServiceFilesTests
{
    [Test]
    public async Task The_same_files_need_no_update_whatever_their_times()
    {
        using var folders = new HostFolders();
        folders.WriteBoth("Quadrant.Host.Service.exe", [1, 2, 3]);
        folders.WriteBoth(@"D3D12\D3D12Core.dll", [4, 5]);
        folders.Age(folders.Installed, "Quadrant.Host.Service.exe");

        await Assert.That(ServiceFiles.Differ(folders.Bundled, folders.Installed)).IsFalse();
    }

    [Test]
    public async Task A_file_with_other_contents_of_the_same_size_needs_an_update()
    {
        using var folders = new HostFolders();
        folders.Write(folders.Bundled, "Quadrant.Host.Agent.exe", [1, 2, 3]);
        folders.Write(folders.Installed, "Quadrant.Host.Agent.exe", [1, 2, 4]);
        folders.Age(folders.Installed, "Quadrant.Host.Agent.exe");

        await Assert.That(ServiceFiles.Differ(folders.Bundled, folders.Installed)).IsTrue();
    }

    [Test]
    public async Task A_difference_past_the_first_chunk_is_found()
    {
        using var folders = new HostFolders();
        var bytes = new byte[200_000];
        folders.Write(folders.Bundled, "Quadrant.Host.Agent.exe", bytes);
        bytes[^1] = 1;
        folders.Write(folders.Installed, "Quadrant.Host.Agent.exe", bytes);
        folders.Age(folders.Installed, "Quadrant.Host.Agent.exe");

        await Assert.That(ServiceFiles.Differ(folders.Bundled, folders.Installed)).IsTrue();
    }

    [Test]
    public async Task A_file_of_the_same_size_and_time_is_taken_as_the_same()
    {
        using var folders = new HostFolders();
        folders.Write(folders.Bundled, "Quadrant.Host.Agent.exe", [1, 2, 3]);
        folders.Write(folders.Installed, "Quadrant.Host.Agent.exe", [1, 2, 4]);
        folders.Age(folders.Bundled, "Quadrant.Host.Agent.exe");
        folders.Age(folders.Installed, "Quadrant.Host.Agent.exe");

        await Assert.That(ServiceFiles.Differ(folders.Bundled, folders.Installed)).IsFalse();
    }

    [Test]
    public async Task A_file_missing_from_the_install_needs_an_update()
    {
        using var folders = new HostFolders();
        folders.WriteBoth("Quadrant.Host.Service.exe", [1]);
        folders.Write(folders.Bundled, "msquic.dll", [2]);

        await Assert.That(ServiceFiles.Differ(folders.Bundled, folders.Installed)).IsTrue();
    }

    [Test]
    public async Task No_install_at_all_needs_an_update()
    {
        using var folders = new HostFolders();
        folders.Write(folders.Bundled, "Quadrant.Host.Service.exe", [1]);
        Directory.Delete(folders.Installed);

        await Assert.That(ServiceFiles.Differ(folders.Bundled, folders.Installed)).IsTrue();
    }

    [Test]
    public async Task Files_only_the_install_has_and_bundled_logs_are_left_out()
    {
        using var folders = new HostFolders();
        folders.WriteBoth("Quadrant.Host.Service.exe", [1]);
        folders.Write(folders.Installed, "written-by-the-service.dat", [2]);
        folders.Write(folders.Bundled, @"logs\agent.log", [3]);
        folders.Write(folders.Bundled, "Quadrant.Host.Agent.runtimeconfig.dev.json", [4]);

        await Assert.That(ServiceFiles.Differ(folders.Bundled, folders.Installed)).IsFalse();
    }

    private sealed class HostFolders : IDisposable
    {
        private readonly TemporaryDirectory _root = new();

        public HostFolders()
        {
            Directory.CreateDirectory(Bundled);
            Directory.CreateDirectory(Installed);
        }

        public string Bundled => Path.Combine(_root.Path, "bundled");

        public string Installed => Path.Combine(_root.Path, "installed");

        public void Write(string folder, string file, byte[] contents)
        {
            var path = Path.Combine(folder, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, contents);
        }

        /// <summary>Sets a file's time to a fixed one in the past.</summary>
        public void Age(string folder, string file) => File.SetLastWriteTimeUtc(Path.Combine(folder, file), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        public void WriteBoth(string file, byte[] contents)
        {
            Write(Bundled, file, contents);
            Write(Installed, file, contents);
        }

        public void Dispose() => _root.Dispose();
    }
}
