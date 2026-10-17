using System.ComponentModel;
using System.Diagnostics;
using Quadrant.Interop;
using Quadrant.Transport.Hosting;

namespace Quadrant.Client;

/// <summary>
/// The Quadrant service on this PC, as the shell sees and steers it. Whether it is installed and running comes from
/// Windows; everything else from the service's pipe, which answers only the app at the console. Installing, updating
/// and removing it run the service exe in the app's Host folder as an administrator.
/// </summary>
internal sealed class ServiceHost : IHostControl
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(15);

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
        return new HostView(state, status.Agent, failure);
    }

    /// <summary>Starts the service first if it was stopped, which interactive users may.</summary>
    public Task SetHostingAsync(bool hosting) => Task.Run(async () =>
    {
        if (hosting && Query().State == ServiceState.Stopped)
            WindowsService.Start(HostService.ServiceName, StartTimeout);

        await SendAsync(pid => HostService.SetHostingAsync(pid, hosting)).ConfigureAwait(false);
    });

    public Task AllowPairingAsync() => Task.Run(() => SendAsync(HostService.AllowPairingAsync));

    /// <summary>Installs or updates the service; null when the user declined the UAC prompt, else the exit code.</summary>
    public static Task<int?> InstallAsync(bool allowCtrlAltDel) => RunElevatedAsync(allowCtrlAltDel ? ["install", "--allow-ctrl-alt-del"] : ["install"]);

    public static Task<int?> UninstallAsync() => RunElevatedAsync(["uninstall"]);

    /// <summary>
    /// True when the installed service or agent differs from the one in the app's Host folder, as after an update
    /// of the app or a rebuild. The install copies each file with its time, so sizes and times tell.
    /// </summary>
    public static bool NeedsUpdate()
    {
        try
        {
            return HostService.InstalledFiles(LocalAgent.HostDirectory).Any(file =>
            {
                var bundled = new FileInfo(Path.Combine(LocalAgent.HostDirectory, file));
                var installed = new FileInfo(Path.Combine(HostService.InstallDirectory, file));
                return !installed.Exists || installed.Length != bundled.Length || installed.LastWriteTimeUtc != bundled.LastWriteTimeUtc;
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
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
    private static async Task SendAsync(Func<int, Task<ServiceStatus>> request)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                var info = Query();
                if (info.State != ServiceState.Running)
                    throw new HostServiceException("The Quadrant service is not running.", unreachable: true);

                await request(info.ProcessId).ConfigureAwait(false);
                return;
            }
            catch (HostServiceException e) when (e.Unreachable && Stopwatch.GetElapsedTime(started) < StartTimeout)
            {
                await Task.Delay(250).ConfigureAwait(false);
            }
        }
    }

    private static async Task<int?> RunElevatedAsync(string[] args)
    {
        var start = new ProcessStartInfo(Path.Combine(LocalAgent.HostDirectory, HostService.ExecutableName))
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = LocalAgent.HostDirectory,
        };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);

        try
        {
            using var process = Process.Start(start)!;
            await process.WaitForExitAsync();
            return process.ExitCode;
        }
        catch (Win32Exception e) when (e.NativeErrorCode == Cancelled)
        {
            return null;
        }
    }
}
