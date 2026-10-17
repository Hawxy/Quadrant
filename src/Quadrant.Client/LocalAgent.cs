using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using Quadrant.Transport.Hosting;
using Quadrant.Transport.Security;

namespace Quadrant.Client;

internal enum HostingState
{
    Off,

    /// <summary>The agent this app started has not reported in yet.</summary>
    Starting,

    /// <summary>An agent in this user's data directory is running, started here or by hand.</summary>
    Running,

    /// <summary>An agent this app cannot see into is running: the service's, or one with another data directory.</summary>
    Elsewhere,
}

/// <summary>
/// The host agent on this PC, as the shell sees and steers it. The agent runs in its own process and reports through
/// its status file; it is stopped or asked to pair through named events. An agent the shell starts lives only as long
/// as the shell: the shell stops it on closing, and Windows ends it with the shell's process in any other case,
/// since it is started with <see cref="ProcessStartInfo.KillOnParentExit"/>.
/// </summary>
internal sealed class LocalAgent
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private SafeProcessHandle? _owned;
    private bool _reported;

    public static string LogFile => Path.Combine(LocalHost.UserDataDirectory, "agent.log");

    /// <summary>Why the agent this app started exited before it was asked to, once; null otherwise.</summary>
    public string? TakeFailure()
    {
        if (_owned is null || !_owned.TryWaitForExit(TimeSpan.Zero, out var exit))
            return null;

        Release();
        var last = LastLogLine();
        return last is null ? $"The host exited with code {exit.ExitCode}." : $"The host exited: {last}";
    }

    public (HostingState State, HostStatus? Status) Check()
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

    /// <summary>Starts the agent from <paramref name="path"/>, or from the Host folder next to the app.</summary>
    /// <exception cref="FileNotFoundException">No agent there.</exception>
    public void Start(string? path)
    {
        path ??= DefaultPath();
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
    public async Task StopAsync(HostStatus? status)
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

    /// <summary>
    /// Stops the agent this shell started, as the shell closes: asks first so it can clean up, then ends it. An agent
    /// started elsewhere goes on.
    /// </summary>
    public void StopOwned()
    {
        if (_owned is not { } owned)
            return;

        Signal(LocalHost.StopEventName(owned.ProcessId));
        owned.WaitForExitOrKillOnTimeout(StopTimeout);
        Release();
    }

    /// <summary>Opens pairing with a new PIN, which then shows in the status.</summary>
    public static void AllowPairing(HostStatus status) => Signal(LocalHost.PairEventName(status.ProcessId));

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
        var beside = Path.Combine(AppContext.BaseDirectory, "Host", LocalHost.AgentProcessName + ".exe");
        return File.Exists(beside) ? beside : Path.Combine(AppContext.BaseDirectory, LocalHost.AgentProcessName + ".exe");
    }

    private static string? LastLogLine()
    {
        try
        {
            using var file = new FileStream(LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file);
            return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault(l => !l.StartsWith("at ", StringComparison.Ordinal) && !l.StartsWith("---", StringComparison.Ordinal));
        }
        catch (IOException)
        {
            return null;
        }
    }
}
