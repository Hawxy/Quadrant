using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using Quadrant.Transport.Hosting;
using Quadrant.Transport.Security;

namespace Quadrant.Client;

/// <summary>
/// The host agent this app starts, as the shell sees and steers it. The agent runs in its own process and reports
/// through its status file; it is stopped or asked to pair through named events. It lives only as long as the shell:
/// the shell stops it on closing, and Windows ends it with the shell's process in any other case, since it is started
/// with <see cref="ProcessStartInfo.KillOnParentExit"/>. Whether it runs is remembered in the settings.
/// </summary>
internal sealed class LocalAgent(ClientSettings settings) : IHostControl
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private SafeProcessHandle? _owned;
    private bool _reported;
    private HostStatus? _status;

    /// <summary>The Host folder next to the app, which holds the agent and the service.</summary>
    public static string HostDirectory => Path.Combine(AppContext.BaseDirectory, "Host");

    public static string LogFile => Path.Combine(LocalHost.UserDataDirectory, "agent.log");

    public bool IsService => false;

    public void Resume()
    {
        if (settings.Hosting && Check().State == HostingState.Off)
            Start();
    }

    public Task<HostView> CheckAsync()
    {
        string? failure = null;
        if (TakeFailure() is { } reason)
        {
            settings.Hosting = false;
            settings.Save();
            failure = $"{reason} The full log is {LogFile}.";
        }

        var (state, status) = Check();
        _status = status;
        return Task.FromResult(new HostView(state, status, failure));
    }

    public async Task SetHostingAsync(bool hosting)
    {
        settings.Hosting = hosting;
        settings.Save();
        if (!hosting)
        {
            await StopAsync(_status);
            return;
        }

        try
        {
            Start();
        }
        catch
        {
            settings.Hosting = false;
            settings.Save();
            throw;
        }
    }

    public Task AllowPairingAsync()
    {
        if (_status is { } status)
            Signal(LocalHost.PairEventName(status.ProcessId));

        return Task.CompletedTask;
    }

    /// <summary>Stops the agent this shell started: asks first so it can clean up, then ends it. An agent started elsewhere goes on.</summary>
    public void Close()
    {
        if (_owned is not { } owned)
            return;

        Signal(LocalHost.StopEventName(owned.ProcessId));
        owned.WaitForExitOrKillOnTimeout(StopTimeout);
        Release();
    }

    /// <summary>Why the agent this app started exited before it was asked to, once; null otherwise.</summary>
    private string? TakeFailure()
    {
        if (_owned is null || !_owned.TryWaitForExit(TimeSpan.Zero, out var exit))
            return null;

        Release();
        return LocalHost.ExitReason(LogFile, exit.ExitCode);
    }

    private (HostingState State, HostStatus? Status) Check()
    {
        if (LocalHost.ReadStatus(LocalHost.UserDataDirectory) is { } status && IsAgent(status.ProcessId))
        {
            _reported |= status.ProcessId == _owned?.ProcessId;
            return (HostingState.Running, status);
        }

        if (_owned is not null && !_reported)
            return (HostingState.Starting, null);

        var others = Process.GetProcessesByName(LocalHost.AgentProcessName);
        foreach (var other in others)
            other.Dispose();

        return (others.Length > 0 ? HostingState.Elsewhere : HostingState.Off, null);
    }

    /// <summary>Starts the agent from the settings' path, or from the Host folder next to the app.</summary>
    /// <exception cref="FileNotFoundException">No agent there.</exception>
    private void Start()
    {
        var path = settings.AgentPath ?? DefaultPath();
        if (!File.Exists(path))
            throw new FileNotFoundException($"The host agent was not found at {path}.", path);

        SecureDirectory.Prepare(LocalHost.UserDataDirectory);
        if (File.Exists(LogFile))
            File.Move(LogFile, Path.ChangeExtension(LogFile, ".previous.log"), overwrite: true);

        Release();
        _owned = SafeProcessHandle.Start(new ProcessStartInfo(path, new[] { "serve", "--log", LogFile })
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(path)!,
            KillOnParentExit = true,
            InheritedHandles = [],
        });
    }

    /// <summary>Asks the agent to stop, and ends it if it has not within a few seconds; one still starting is ended at once.</summary>
    private async Task StopAsync(HostStatus? status)
    {
        if (status is null)
        {
            _owned?.Kill();
            Release();
            return;
        }

        var handle = status.ProcessId == _owned?.ProcessId ? _owned : SafeProcessHandle.TryOpen(status.ProcessId, out var opened) ? opened : null;
        _owned = null;
        _reported = false;
        if (handle is null)
            return;

        using (handle)
        {
            Signal(LocalHost.StopEventName(status.ProcessId));
            using var timeout = new CancellationTokenSource(StopTimeout);
            await handle.WaitForExitOrKillOnCancellationAsync(timeout.Token);
        }
    }

    private void Release()
    {
        _owned?.Dispose();
        _owned = null;
        _reported = false;
    }

    private static void Signal(string name)
    {
        if (EventWaitHandle.TryOpenExisting(name, out var handle))
        {
            using (handle)
                handle.Set();
        }
    }

    private static bool IsAgent(int processId)
    {
        if (!Process.TryGetProcessById(processId, out var process))
            return false;

        using (process)
            return !process.HasExited && process.ProcessName == LocalHost.AgentProcessName;
    }

    private static string DefaultPath()
    {
        var beside = Path.Combine(HostDirectory, LocalHost.AgentExecutable);
        return File.Exists(beside) ? beside : Path.Combine(AppContext.BaseDirectory, LocalHost.AgentExecutable);
    }
}
