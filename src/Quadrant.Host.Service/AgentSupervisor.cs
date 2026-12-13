using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using Quadrant.Display;
using Quadrant.Interop;
using Quadrant.Transport.Control;
using Quadrant.Transport.Hosting;
using Quadrant.Transport.Security;

namespace Quadrant.Host.Service;

/// <summary>
/// Keeps one agent running in the session at the console: starts it, restarts it with backoff when it exits, and moves
/// it when the console session changes (user switching, remote session takeover). As a service, it runs the agent only
/// while hosting is on, and the app at the console steers it through <see cref="HostServicePipe"/>: hosting, the
/// agent's preferences, and display changes (<see cref="DisplayTrials"/>).
/// </summary>
internal sealed partial class AgentSupervisor(ILogger<AgentSupervisor> logger, IConfiguration configuration) : BackgroundService, IHostServiceHandler
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    // An agent that ran this long counts as healthy, so the next restart waits only the minimum backoff.
    private static readonly TimeSpan HealthyRun = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _wake = new(0);
    private readonly Lock _lock = new();
    private readonly DisplayTrials _displays = new(logger);
    private HostPreferences _preferences = LocalHost.ReadPreferences(LocalHost.MachineDataDirectory);
    private bool _hosting = true;
    private Agent? _agent;
    private string? _failure;
    private DateTimeOffset? _failedAt;
    private long _pairingAsked;

    public ServiceStatus Status()
    {
        int? agent;
        ServiceStatus status;
        lock (_lock)
        {
            agent = _agent?.ProcessId;
            status = new ServiceStatus(_hosting, null, _failure, _failedAt, _displays.Current, _preferences);
        }

        // The agent's own status, read outside the lock so the supervisor never waits on the file.
        return agent is not null && LocalHost.ReadStatus(LocalHost.MachineDataDirectory) is { } reported && reported.ProcessId == agent
            ? status with { Agent = reported }
            : status;
    }

    /// <summary>Opens pairing once the agent is ready, which may be after hosting turns on; the pipe allows it only to administrators.</summary>
    public void AllowPairing()
    {
        lock (_lock)
            _pairingAsked = Stopwatch.GetTimestamp();

        _wake.Release();
    }

    public void SetHosting(bool hosting)
    {
        lock (_lock)
        {
            if (_hosting == hosting)
                return;

            _hosting = hosting;
            new ServiceSettings { Hosting = hosting }.Save();
        }

        Log.HostingChanged(logger, hosting);
        _wake.Release();
    }

    public void SetPreferences(HostPreferences preferences)
    {
        lock (_lock)
        {
            _preferences = preferences;
            LocalHost.WritePreferences(LocalHost.MachineDataDirectory, preferences);
        }
    }

    public void SetDisplay(string instanceId, int width, int height, uint refreshMilliHertz, string? name) =>
        _displays.Set(instanceId, new DisplayMode(width, height, refreshMilliHertz), name);

    public void ConfirmDisplay(int trialId) => _displays.Confirm(trialId);

    public void ClearDisplay(string instanceId) => _displays.Clear(instanceId);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var asService = WindowsServiceHelpers.IsWindowsService();
        var launch = new AgentLaunch(
            configuration["Agent:Path"] ?? Path.Combine(AppContext.BaseDirectory, LocalHost.AgentExecutable),
            configuration["Agent:Arguments"] ?? "run",
            configuration["Agent:LogDirectory"] ?? (asService ? SecureDirectory.Prepare(HostService.LogDirectory) : Path.Combine(AppContext.BaseDirectory, "logs")),
            asService);

        // From a console, for development, the agent always runs and no app steers it.
        if (asService)
        {
            _hosting = ServiceSettings.Load().Hosting;
            _ = Task.Run(_displays.Recover, stoppingToken);
        }

        Log.Supervising(logger, launch.Path, asService ? "service" : "console");
        await using var pipe = asService ? new HostServicePipe(this, SessionProcess.ActiveConsoleSession, e => Log.PipeFailed(logger, e)) : null;
        var backoff = PollInterval;
        var nextStart = 0L;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var session = asService ? SessionProcess.ActiveConsoleSession() : SessionProcess.SessionOf(Environment.ProcessId);
                bool hosting;
                lock (_lock)
                    hosting = _hosting;

                if (_agent is { } agent)
                {
                    if (agent.Exit is { } exit)
                    {
                        Log.AgentExited(logger, agent.ProcessId, exit.ExitCode);
                        var reason = LocalHost.ExitReason(agent.LogFile, exit.ExitCode);
                        lock (_lock)
                        {
                            _failure = reason;
                            _failedAt = DateTimeOffset.Now;
                        }

                        backoff = agent.Uptime >= HealthyRun ? PollInterval : backoff;
                        Release(agent);
                    }
                    else if (agent.Session != session || !hosting)
                    {
                        if (hosting)
                            Log.SessionChanged(logger, agent.Session, session);

                        agent.Stop();
                        Log.AgentStopped(logger, agent.ProcessId);
                        Release(agent);
                        backoff = PollInterval;
                        nextStart = 0;
                    }
                }

                if (_agent is null && hosting && session is { } current && Stopwatch.GetTimestamp() >= nextStart)
                {
                    try
                    {
                        var started = Agent.Start(launch, current);
                        lock (_lock)
                            _agent = started;

                        Log.AgentStarted(logger, started.ProcessId, current, started.LogFile);
                    }
                    catch (Exception e)
                    {
                        Log.StartFailed(logger, e);
                    }

                    nextStart = Stopwatch.GetTimestamp() + (long)(backoff.TotalSeconds * Stopwatch.Frequency);
                    backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
                }

                RelayPairing();
                await _wake.WaitAsync(PollInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (_agent is { } agent)
            {
                agent.Stop();
                Log.AgentStopped(logger, agent.ProcessId);
                Release(agent);
            }
        }
    }

    /// <summary>
    /// Signals an asked-for pairing once the agent has published its status, by which time it listens for the signal.
    /// A request older than a pairing window lapses.
    /// </summary>
    private void RelayPairing()
    {
        lock (_lock)
        {
            if (_pairingAsked == 0)
                return;

            if (Stopwatch.GetElapsedTime(_pairingAsked) > PairingWindow.Lifetime)
            {
                _pairingAsked = 0;
                return;
            }

            if (_agent is { } agent && LocalHost.ReadStatus(LocalHost.MachineDataDirectory) is { } status && status.ProcessId == agent.ProcessId)
            {
                agent.AllowPairing();
                _pairingAsked = 0;
            }
        }
    }

    /// <summary>Forgets the agent under the lock, so a request on the pipe never signals a disposed event.</summary>
    private void Release(Agent agent)
    {
        lock (_lock)
        {
            _agent = null;
            agent.Dispose();
        }
    }

    private static partial class Log
    {
        [LoggerMessage(LogLevel.Information, "Supervising {Path} as a {Mode}")]
        public static partial void Supervising(ILogger logger, string path, string mode);

        [LoggerMessage(LogLevel.Information, "Started agent {ProcessId} in session {Session}, logging to {LogFile}")]
        public static partial void AgentStarted(ILogger logger, int processId, uint session, string logFile);

        [LoggerMessage(LogLevel.Warning, "Agent {ProcessId} exited with code {ExitCode}")]
        public static partial void AgentExited(ILogger logger, int processId, int exitCode);

        [LoggerMessage(LogLevel.Information, "Console session changed from {Old} to {New}; moving the agent")]
        public static partial void SessionChanged(ILogger logger, uint old, uint? @new);

        [LoggerMessage(LogLevel.Information, "Stopped agent {ProcessId}")]
        public static partial void AgentStopped(ILogger logger, int processId);

        [LoggerMessage(LogLevel.Error, "Cannot start the agent")]
        public static partial void StartFailed(ILogger logger, Exception exception);

        [LoggerMessage(LogLevel.Information, "The app turned hosting {Hosting}")]
        public static partial void HostingChanged(ILogger logger, bool hosting);

        [LoggerMessage(LogLevel.Error, "Cannot create the control pipe")]
        public static partial void PipeFailed(ILogger logger, Exception exception);
    }
}

/// <param name="AsService">True when running as a Windows service (SYSTEM in session 0).</param>
internal sealed record AgentLaunch(string Path, string Arguments, string LogDirectory, bool AsService);

/// <summary>
/// A running agent process and the named event that asks it to stop; as a service, also the event that opens its
/// pairing and the one through which it asks for Ctrl+Alt+Del, which only a service can press.
/// </summary>
internal sealed class Agent : IDisposable
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private readonly SafeProcessHandle _process;
    private readonly EventWaitHandle _stop;
    private readonly EventWaitHandle? _pair;
    private readonly EventWaitHandle? _secureAttention;
    private readonly RegisteredWaitHandle? _secureAttentionWait;
    private readonly long _started = Stopwatch.GetTimestamp();

    private Agent(SafeProcessHandle process, EventWaitHandle stop, EventWaitHandle? pair, EventWaitHandle? secureAttention, uint session, string logFile)
    {
        _process = process;
        _stop = stop;
        _pair = pair;
        _secureAttention = secureAttention;
        Session = session;
        LogFile = logFile;
        if (secureAttention is not null)
            _secureAttentionWait = ThreadPool.RegisterWaitForSingleObject(secureAttention, (_, _) => SecureAttention.SendFromService(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    public int ProcessId => _process.ProcessId;

    public uint Session { get; }

    public string LogFile { get; }

    /// <summary>How the agent exited, or null while it runs.</summary>
    public ProcessExitStatus? Exit => _process.TryWaitForExit(TimeSpan.Zero, out var exit) ? exit : null;

    public TimeSpan Uptime => Stopwatch.GetElapsedTime(_started);

    public static Agent Start(AgentLaunch launch, uint session)
    {
        Directory.CreateDirectory(launch.LogDirectory);
        var logFile = System.IO.Path.Combine(launch.LogDirectory, $"agent-{DateTime.Now:yyyyMMdd-HHmmss}.log");

        // A SYSTEM service and the agent it starts in another session share only the global namespace.
        var id = Guid.NewGuid().ToString("N");
        var eventName = $"{(launch.AsService ? "Global" : "Local")}\\QuadrantAgentStop-{id}";
        var stop = new EventWaitHandle(false, EventResetMode.ManualReset, eventName);
        var sasName = $"Global\\QuadrantAgentSas-{id}";
        var secureAttention = launch.AsService ? new EventWaitHandle(false, EventResetMode.AutoReset, sasName) : null;
        var pairName = $"Global\\QuadrantAgentPair-{id}";
        var pair = launch.AsService ? new EventWaitHandle(false, EventResetMode.AutoReset, pairName) : null;
        try
        {
            var arguments = $"{launch.Arguments} --log \"{logFile}\" --stop-event {eventName} --supervisor {Environment.ProcessId}";
            // Pairing opens only when an administrator asks (see AllowPairing), since a paired PC can answer UAC prompts.
            if (launch.AsService)
                arguments += $" --sas-event {sasName} --pair-event {pairName} --pairing off";

            var directory = System.IO.Path.GetDirectoryName(launch.Path)!;
            var process = launch.AsService
                ? SessionProcess.StartWithOwnToken(session, launch.Path, arguments, directory)
                : SafeProcessHandle.Start(new ProcessStartInfo(launch.Path, arguments) { CreateNoWindow = true, WorkingDirectory = directory, InheritedHandles = [] });

            return new Agent(process, stop, pair, secureAttention, session, logFile);
        }
        catch
        {
            stop.Dispose();
            pair?.Dispose();
            secureAttention?.Dispose();
            throw;
        }
    }

    /// <summary>Asks the agent to open pairing; only a service's agent listens.</summary>
    public void AllowPairing() => _pair?.Set();

    /// <summary>Asks the agent to stop and waits for it, ending it after a timeout.</summary>
    public void Stop()
    {
        _stop.Set();
        _process.WaitForExitOrKillOnTimeout(StopTimeout);
    }

    public void Dispose()
    {
        _process.Dispose();
        _secureAttentionWait?.Unregister(null);
        _secureAttention?.Dispose();
        _pair?.Dispose();
        _stop.Dispose();
    }
}
