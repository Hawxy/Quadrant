using System.Diagnostics;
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
/// The host agent on this PC, as the shell sees and steers it. The agent runs in its own process, so hosting goes on
/// after the shell closes; it reports through its status file and is stopped or asked to pair through named events.
/// </summary>
internal sealed class LocalAgent
{
    private Process? _started;

    public static string LogFile => Path.Combine(LocalHost.UserDataDirectory, "agent.log");

    /// <summary>Why the agent this app started exited, once; null otherwise.</summary>
    public string? TakeFailure()
    {
        if (_started is not { HasExited: true } exited)
            return null;

        _started = null;
        var exitCode = exited.ExitCode;
        exited.Dispose();
        var last = LastLogLine();
        return last is null ? $"The host exited with code {exitCode}." : $"The host exited: {last}";
    }

    public (HostingState State, HostStatus? Status) Check()
    {
        if (LocalHost.ReadStatus(LocalHost.UserDataDirectory) is { } status && IsAgent(status.ProcessId))
        {
            _started = null;
            return (HostingState.Running, status);
        }

        if (_started is { HasExited: false })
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

        _started = Process.Start(new ProcessStartInfo(path, new[] { "serve", "--log", LogFile })
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(path)!,
        });
    }

    /// <summary>Asks the agent to stop, and ends it if it has not within a few seconds; one still starting is ended at once.</summary>
    public async Task StopAsync(HostStatus? status)
    {
        if (_started is { } starting)
        {
            _started = null;
            using (starting)
            {
                if (status is null && !starting.HasExited)
                    starting.Kill();
            }
        }

        if (status is null)
            return;

        Process process;
        try
        {
            process = Process.GetProcessById(status.ProcessId);
        }
        catch (ArgumentException)
        {
            return;
        }

        using (process)
        {
            Signal(LocalHost.StopEventName(status.ProcessId));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill();
            }
        }
    }

    /// <summary>Opens pairing with a new PIN, which then shows in the status.</summary>
    public static void AllowPairing(HostStatus status) => Signal(LocalHost.PairEventName(status.ProcessId));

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
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited && process.ProcessName == LocalHost.AgentProcessName;
        }
        catch (ArgumentException)
        {
            return false;
        }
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
