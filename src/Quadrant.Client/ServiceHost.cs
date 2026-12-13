using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using Quadrant.Client.Updates;
using Quadrant.Display;
using Quadrant.Interop;
using Quadrant.Transport.Hosting;

namespace Quadrant.Client;

/// <summary>
/// The Quadrant service on this PC, as the shell sees and steers it. Whether it is installed and running comes from
/// Windows; everything else from the service's pipe, which answers only the app at the console. Installing, updating
/// and removing it run the service exe in the app's Host folder as an administrator. Display changes run in the
/// service, with no UAC prompt.
/// </summary>
internal sealed class ServiceHost : IHostControl
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DisplayTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan DisplayPoll = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan UninstallTimeout = TimeSpan.FromSeconds(25);

    // ERROR_CANCELLED: the user declined the UAC prompt.
    private const int Cancelled = 1223;

    // Failures from before the app opened are old news.
    private DateTimeOffset _shownFailure = DateTimeOffset.Now;

    public bool IsService => true;

    public static bool IsInstalled() => Query().State != ServiceState.NotInstalled;

    public void Resume()
    {
    }

    public void Close()
    {
    }

    public async Task<HostView> CheckAsync()
    {
        var info = await Task.Run(Query).ConfigureAwait(false);
        switch (info.State)
        {
            case ServiceState.NotInstalled:
                return new HostView(HostingState.Unavailable, null, Detail: "The Quadrant service was removed. Open Quadrant again to share this PC without it.");
            case ServiceState.Stopped or ServiceState.Stopping:
                return new HostView(HostingState.Off, null, Detail: "Off. The Quadrant service is not running; turning this on starts it.");
            case ServiceState.Starting:
                return new HostView(HostingState.Unavailable, null, Detail: "Waiting for the Quadrant service...");
        }

        ServiceStatus status;
        try
        {
            status = await HostService.StatusAsync(info.ProcessId).ConfigureAwait(false);
        }
        catch (HostServiceException e)
        {
            return new HostView(HostingState.Unavailable, null, Detail: e.Message);
        }

        string? failure = null;
        if (status.FailedAt is { } failedAt && failedAt > _shownFailure)
        {
            _shownFailure = failedAt;
            failure = $"{status.Failure} The full log is in {HostService.LogDirectory}, which administrators can read.";
        }

        var state = !status.Hosting ? HostingState.Off : status.Agent is null ? HostingState.Starting : HostingState.Running;
        return new HostView(state, status.Agent, failure, Preferences: status.Preferences);
    }

    /// <summary>Starts the service first if it was stopped, which interactive users may.</summary>
    public Task SetHostingAsync(bool hosting) => Task.Run(async () =>
    {
        if (hosting && Query().State == ServiceState.Stopped)
            WindowsService.Start(HostService.ServiceName, StartTimeout);

        await SendAsync(pid => HostService.SetHostingAsync(pid, hosting)).ConfigureAwait(false);
    });

    /// <summary>Through a UAC prompt, since the service lets only administrators open pairing; a declined prompt changes nothing.</summary>
    public async Task AllowPairingAsync()
    {
        if (await RunElevatedAsync(["allow-pairing"]).ConfigureAwait(false) is not (null or 0))
            throw new HostServiceException("The Quadrant service did not open pairing.", unreachable: false);
    }

    public Task SetPreferencesAsync(HostPreferences preferences) => Task.Run(() => SendAsync(pid => HostService.SetPreferencesAsync(pid, preferences)));

    public Task<DisplayChangeResult?> SetDisplayAsync(string instanceId, DisplayMode mode, string? name, ConfirmChange confirm) =>
        FollowAsync(pid => HostService.SetDisplayAsync(pid, instanceId, mode.Width, mode.Height, mode.RefreshMilliHertz, name), confirm);

    public Task<DisplayChangeResult?> ClearDisplayAsync(string instanceId) => FollowAsync(pid => HostService.ClearDisplayAsync(pid, instanceId), confirm: null);

    /// <summary>Starts a display change in the service and follows it to the end, asking <paramref name="confirm"/> when the service waits for it.</summary>
    private static Task<DisplayChangeResult?> FollowAsync(Func<int, Task<ServiceStatus>> request, ConfirmChange? confirm) => Task.Run<DisplayChangeResult?>(async () =>
    {
        ServiceStatus status;
        try
        {
            status = await SendAsync(request).ConfigureAwait(false);
        }
        catch (HostServiceException e)
        {
            return new DisplayChangeResult(DisplayChangeOutcome.Refused, e.Message);
        }

        var trialId = status.Display?.Id ?? 0;
        var asked = false;
        var started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) < DisplayTimeout)
        {
            if (status.Display is not { } trial || trial.Id != trialId)
                return new DisplayChangeResult(DisplayChangeOutcome.Refused, "The Quadrant service lost track of the display change.");

            switch (trial.State)
            {
                case DisplayTrialState.Kept:
                    return new DisplayChangeResult(DisplayChangeOutcome.Kept, trial.Message ?? "Done.");
                case DisplayTrialState.Reverted:
                    return new DisplayChangeResult(DisplayChangeOutcome.Reverted, trial.Message ?? "The change was put back.");
                case DisplayTrialState.Refused:
                    return new DisplayChangeResult(DisplayChangeOutcome.Refused, trial.Message ?? "The change was refused.");
                case DisplayTrialState.AwaitingConfirmation when !asked && confirm is not null:
                    asked = true;
                    if (await DisplayChange.AskAsync(confirm, DisplayChangeOptions.DefaultConfirmTimeout).ConfigureAwait(false))
                        status = await SendAsync(pid => HostService.ConfirmDisplayAsync(pid, trialId)).ConfigureAwait(false);

                    continue;
            }

            await Task.Delay(DisplayPoll).ConfigureAwait(false);
            status = await SendAsync(HostService.StatusAsync).ConfigureAwait(false);
        }

        return new DisplayChangeResult(DisplayChangeOutcome.Refused, "The Quadrant service did not finish the display change.");
    });

    /// <summary>Installs or updates the service; null when the user declined the UAC prompt, else the exit code.</summary>
    /// <param name="allowPairing">Opens pairing once hosting runs, for a new install that every PC must pair with.</param>
    public static Task<int?> InstallAsync(bool allowCtrlAltDel, bool allowPairing) =>
        RunElevatedAsync(["install", .. allowCtrlAltDel ? ["--allow-ctrl-alt-del"] : (string[])[], .. allowPairing ? ["--allow-pairing"] : (string[])[]]);

    public static Task<int?> UninstallAsync() => RunElevatedAsync(["uninstall"]);

    /// <summary>True when the installed service or agent differs from the one in the app's Host folder, as after an update of the app or a rebuild.</summary>
    public static bool NeedsUpdate()
    {
        try
        {
            return ServiceFiles.Differ(LocalAgent.HostDirectory, HostService.InstallDirectory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Removes the service before the app is uninstalled, through a UAC prompt. The service exe runs from a copy in
    /// the temporary folder, since the uninstall deletes the Host folder, and a published Host's exe is NativeAOT, so
    /// it needs no other file. Velopack ends this hook after 30 s, so it waits only so long; a declined prompt leaves
    /// the service installed.
    /// </summary>
    public static void RemoveBeforeUninstall()
    {
        if (!IsInstalled())
            return;

        var directory = Directory.CreateTempSubdirectory("quadrant-uninstall-").FullName;
        var copy = Path.Combine(directory, HostService.ExecutableName);
        File.Copy(Path.Combine(LocalAgent.HostDirectory, HostService.ExecutableName), copy);
        using (var process = StartElevated(copy, (string[])["uninstall"]))
        {
            if (process is not null && !process.TryWaitForExit(UninstallTimeout, out _))
                return;
        }

        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static ServiceInfo Query()
    {
        try
        {
            return WindowsService.Query(HostService.ServiceName);
        }
        catch (Win32Exception)
        {
            return new ServiceInfo(ServiceState.NotInstalled, 0);
        }
    }

    /// <summary>
    /// Sends a request to the service, waiting up to a few seconds while it cannot be reached: its pipe appears a
    /// moment after the service starts. A refusal is final.
    /// </summary>
    private static async Task<ServiceStatus> SendAsync(Func<int, Task<ServiceStatus>> request)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                var info = Query();
                if (info.State != ServiceState.Running)
                    throw new HostServiceException("The Quadrant service is not running.", unreachable: true);

                return await request(info.ProcessId).ConfigureAwait(false);
            }
            catch (HostServiceException e) when (e.Unreachable && Stopwatch.GetElapsedTime(started) < StartTimeout)
            {
                await Task.Delay(250).ConfigureAwait(false);
            }
        }
    }

    private static async Task<int?> RunElevatedAsync(string[] args)
    {
        using var process = StartElevated(args);
        return process is null ? null : (await process.WaitForExitAsync()).ExitCode;
    }

    /// <summary>Starts the service exe in the app's Host folder as an administrator; null when the user declined the UAC prompt.</summary>
    internal static SafeProcessHandle? StartElevated(IEnumerable<string> args) => StartElevated(Path.Combine(LocalAgent.HostDirectory, HostService.ExecutableName), args);

    private static SafeProcessHandle? StartElevated(string path, IEnumerable<string> args)
    {
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(path)!,
        };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);

        try
        {
            return SafeProcessHandle.Start(start);
        }
        catch (Win32Exception e) when (e.NativeErrorCode == Cancelled)
        {
            return null;
        }
    }
}
