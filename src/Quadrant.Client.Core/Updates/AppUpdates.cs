using System.Reflection;

namespace Quadrant.Client.Updates;

public enum UpdateState
{
    /// <summary>The app runs from a build, not an installed release.</summary>
    Unavailable,
    UpToDate,
    Checking,
    Available,
    Downloading,

    /// <summary>Downloaded; it installs when the app restarts.</summary>
    Ready,

    /// <summary>The last check failed; <see cref="UpdateStatus.Error"/> says why.</summary>
    Failed,
}

/// <param name="Version">The release found, from <see cref="UpdateState.Available"/> on.</param>
/// <param name="Progress">The download's progress in percent.</param>
/// <param name="Error">Why the last check or download failed.</param>
public sealed record UpdateStatus(UpdateState State, string? Version = null, int Progress = 0, string? Error = null);

/// <summary>
/// The app's own updates: checks its feed when asked and every few hours, downloads a release when the user chooses
/// to, and restarts into it. Each release is offered until the user dismisses it. A failed check while a release is
/// already found keeps that release. <see cref="Changed"/> may be raised on any thread.
/// </summary>
public sealed class AppUpdates(IUpdateFeed feed)
{
    /// <summary>Asks the restarted app to update the installed Quadrant service too, as the user already chose to update.</summary>
    public const string UpdateServiceArgument = "--update-service";

    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(4);

    private string? _dismissed;

    public UpdateStatus Status { get; private set; } = new(feed.IsInstalled ? UpdateState.UpToDate : UpdateState.Unavailable);

    public event Action<UpdateStatus>? Changed;

    /// <summary>True while a found release waits for the user, unless they dismissed that release.</summary>
    public bool ShouldOffer => Status.Version is { } version && version != _dismissed;

    /// <summary>The running app's version, without build metadata.</summary>
    public static string CurrentVersion(Assembly assembly)
    {
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        var metadata = version.IndexOf('+', StringComparison.Ordinal);
        return metadata < 0 ? version : version[..metadata];
    }

    /// <summary>Checks now, then every <see cref="CheckInterval"/>.</summary>
    public async Task RunAsync()
    {
        if (!feed.IsInstalled)
            return;

        using var timer = new PeriodicTimer(CheckInterval);
        do
        {
            await CheckAsync();
        }
        while (await timer.WaitForNextTickAsync());
    }

    /// <summary>Asks the feed for a newer release. Does nothing while a check or download runs, or once a release is downloaded.</summary>
    public async Task<UpdateStatus> CheckAsync(CancellationToken cancellation = default)
    {
        if (Status.State is UpdateState.Unavailable or UpdateState.Checking or UpdateState.Downloading or UpdateState.Ready)
            return Status;

        var before = Status;
        Set(before with { State = UpdateState.Checking, Error = null });
        try
        {
            var version = await feed.CheckAsync(cancellation);
            Set(version is null ? new UpdateStatus(UpdateState.UpToDate) : new UpdateStatus(UpdateState.Available, version));
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Set(before);
            throw;
        }
        catch (Exception e)
        {
            Set(before.State == UpdateState.Available ? before : new UpdateStatus(UpdateState.Failed, Error: e.Message));
        }

        return Status;
    }

    /// <summary>Downloads the found release; true once it is ready to install. A failed or cancelled download leaves it available.</summary>
    public async Task<bool> DownloadAsync(CancellationToken cancellation = default)
    {
        if (Status is not { State: UpdateState.Available, Version: { } version })
            return Status.State == UpdateState.Ready;

        Set(new UpdateStatus(UpdateState.Downloading, version));
        try
        {
            await feed.DownloadAsync(percent => Set(new UpdateStatus(UpdateState.Downloading, version, Math.Clamp(percent, 0, 100))), cancellation);
        }
        catch (Exception e)
        {
            Set(new UpdateStatus(UpdateState.Available, version, Error: e is OperationCanceledException ? null : e.Message));
            return false;
        }

        Set(new UpdateStatus(UpdateState.Ready, version, 100));
        return true;
    }

    /// <summary>Stops offering the found release; a newer one is offered again.</summary>
    public void Dismiss()
    {
        _dismissed = Status.Version;
        Changed?.Invoke(Status);
    }

    /// <summary>Installs the downloaded release and restarts into it, asking it to update the service when <paramref name="updateService"/>; ends this process.</summary>
    /// <exception cref="InvalidOperationException">No release is downloaded.</exception>
    public void Restart(bool updateService)
    {
        if (Status.State != UpdateState.Ready)
            throw new InvalidOperationException("No update is downloaded.");

        feed.ApplyAndRestart(updateService ? [UpdateServiceArgument] : []);
    }

    private void Set(UpdateStatus status)
    {
        if (status == Status)
            return;

        Status = status;
        Changed?.Invoke(status);
    }
}
