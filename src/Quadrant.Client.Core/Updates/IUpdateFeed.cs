namespace Quadrant.Client.Updates;

/// <summary>Where the app's releases come from, and how one replaces the running app.</summary>
public interface IUpdateFeed
{
    /// <summary>False when the app runs from a build rather than an installed release, so it cannot update itself.</summary>
    bool IsInstalled { get; }

    /// <summary>The newest release's version when it is newer than the running app, else null.</summary>
    Task<string?> CheckAsync(CancellationToken cancellation);

    /// <summary>Downloads the release the last check found, reporting progress in percent.</summary>
    Task DownloadAsync(Action<int> progress, CancellationToken cancellation);

    /// <summary>Installs the downloaded release and starts it with <paramref name="restartArgs"/>; ends this process.</summary>
    void ApplyAndRestart(IReadOnlyList<string> restartArgs);
}
