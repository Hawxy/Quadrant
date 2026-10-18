using Quadrant.Client.Updates;
using Velopack;
using Velopack.Sources;

namespace Quadrant.Client;

/// <summary>
/// Quadrant's releases on GitHub, through Velopack. An installed app reads the channel it was packed for (win-x64 or
/// win-arm64), so each architecture finds its own packages. Prereleases are left out.
/// </summary>
internal sealed class VelopackFeed : IUpdateFeed
{
    private const string RepositoryUrl = "https://github.com/Hawxy/Quadrant";

    private readonly UpdateManager _manager = new(new GithubSource(RepositoryUrl, accessToken: null, prerelease: false));
    private UpdateInfo? _found;

    public bool IsInstalled => _manager.IsInstalled;

    private UpdateInfo Found => _found ?? throw new InvalidOperationException("No update was found.");

    public async Task<string?> CheckAsync(CancellationToken cancellation)
    {
        _found = await _manager.CheckForUpdatesAsync().WaitAsync(cancellation);
        return _found?.TargetFullRelease.Version.ToString();
    }

    public Task DownloadAsync(Action<int> progress, CancellationToken cancellation) =>
        _manager.DownloadUpdatesAsync(Found, progress, cancellation);

    public void ApplyAndRestart(IReadOnlyList<string> restartArgs) =>
        _manager.ApplyUpdatesAndRestart(Found.TargetFullRelease, [.. restartArgs]);
}
