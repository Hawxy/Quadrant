using Quadrant.Transport.Hosting;

namespace Quadrant.Client.Updates;

/// <summary>Compares the Host folder an app carries with the copy the Quadrant service runs from.</summary>
public static class ServiceFiles
{
    private const int ChunkSize = 64 * 1024;

    /// <summary>
    /// True when installing from <paramref name="bundled"/> would change <paramref name="installed"/>: one of its
    /// files is missing there or has other contents. The install copies each file with its time, so a file of the
    /// same size and time is the same; contents decide otherwise, since an app update writes every file again. Files
    /// only the installed copy has are left out, as the service may write its own.
    /// </summary>
    public static bool Differ(string bundled, string installed)
    {
        var left = new byte[ChunkSize];
        var right = new byte[ChunkSize];
        return HostService.InstalledFiles(bundled).Any(file => !Same(new FileInfo(Path.Combine(bundled, file)), new FileInfo(Path.Combine(installed, file)), left, right));
    }

    private static bool Same(FileInfo first, FileInfo second, byte[] left, byte[] right)
    {
        if (!second.Exists || first.Length != second.Length)
            return false;

        if (first.LastWriteTimeUtc == second.LastWriteTimeUtc)
            return true;

        using var a = new FileStream(first.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        using var b = new FileStream(second.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        while (true)
        {
            var read = a.ReadAtLeast(left, ChunkSize, throwOnEndOfStream: false);
            if (read == 0)
                return true;

            b.ReadExactly(right, 0, read);
            if (!left.AsSpan(0, read).SequenceEqual(right.AsSpan(0, read)))
                return false;
        }
    }
}
