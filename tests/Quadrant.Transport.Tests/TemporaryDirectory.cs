namespace Quadrant.Transport.Tests;

/// <summary>A new directory under the temporary folder, deleted with everything in it.</summary>
internal sealed class TemporaryDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("quadrant-").FullName;

    public void Dispose() => Directory.Delete(Path, recursive: true);
}
