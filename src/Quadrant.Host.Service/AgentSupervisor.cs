using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Quadrant.Interop;

namespace Quadrant.Host.Service;

/// <summary>
/// Keeps one agent running in the session at the console: starts it, restarts it with backoff when it exits, and moves
/// it when the console session changes (user switching, remote session takeover).
/// </summary>
internal sealed partial class AgentSupervisor(ILogger<AgentSupervisor> logger, IConfiguration configuration) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    // An agent that ran this long counts as healthy, so the next restart waits only the minimum backoff.
    private static readonly TimeSpan HealthyRun = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var asService = WindowsServiceHelpers.IsWindowsService();
        var launch = new AgentLaunch(
            configuration["Agent:Path"] ?? Path.Combine(AppContext.BaseDirectory, "Quadrant.Host.Agent.exe"),
            configuration["Agent:Arguments"] ?? "run",
            configuration["Agent:LogDirectory"] ?? Path.Combine(AppContext.BaseDirectory, "logs"),
            asService);

        Log.Supervising(logger, launch.Path, asService ? "service" : "console");
        Agent? agent = null;
        var backoff = PollInterval;
        var nextStart = 0L;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var session = asService ? SessionProcess.ActiveConsoleSession() : SessionProcess.SessionOf(Environment.ProcessId);
                if (agent is not null)
                {
                    if (agent.HasExited)
                    {
                        Log.AgentExited(logger, agent.ProcessId, agent.ExitCode);
                        backoff = agent.Uptime >= HealthyRun ? PollInterval : backoff;
                        agent.Dispose();
                        agent = null;
                    }
                    else if (agent.Session != session)
                    {
                        Log.SessionChanged(logger, agent.Session, session);
                        agent.Stop();
                        agent.Dispose();
                        agent = null;
                        backoff = PollInterval;
                        nextStart = 0;
                    }
                }

                if (agent is null && session is { } current && Stopwatch.GetTimestamp() >= nextStart)
                {
                    try
                    {
                        agent = Agent.Start(launch, current);
                        Log.AgentStarted(logger, agent.ProcessId, current, agent.LogFile);
                    }
                    catch (Exception e)
                    {
                        Log.StartFailed(logger, e);
                    }

                    nextStart = Stopwatch.GetTimestamp() + (long)(backoff.TotalSeconds * Stopwatch.Frequency);
                    backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
                }

                await Task.Delay(PollInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (agent is not null)
            {
                agent.Stop();
                Log.AgentStopped(logger, agent.ProcessId);
                agent.Dispose();
            }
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
    }
}

/// <param name="AsService">True when running as a Windows service (SYSTEM in session 0).</param>
internal sealed record AgentLaunch(string Path, string Arguments, string LogDirectory, bool AsService);

/// <summary>
/// A running agent process, the named event that asks it to stop, and, as a service, the event through which it asks
/// for Ctrl+Alt+Del, which only a service can press.
/// </summary>
internal sealed class Agent : IDisposable
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private readonly Process _process;
    private readonly EventWaitHandle _stop;
    private readonly EventWaitHandle? _secureAttention;
    private readonly RegisteredWaitHandle? _secureAttentionWait;
    private readonly long _started = Stopwatch.GetTimestamp();

    private Agent(Process process, EventWaitHandle stop, EventWaitHandle? secureAttention, uint session, string logFile)
    {
        _process = process;
        _stop = stop;
        _secureAttention = secureAttention;
        Session = session;
        LogFile = logFile;
        if (secureAttention is not null)
            _secureAttentionWait = ThreadPool.RegisterWaitForSingleObject(secureAttention, (_, _) => SecureAttention.SendFromService(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    public int ProcessId => _process.Id;

    public uint Session { get; }

    public string LogFile { get; }

    public bool HasExited => _process.HasExited;

    public int ExitCode => _process.ExitCode;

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
        try
        {
            var arguments = $"{launch.Arguments} --log \"{logFile}\" --stop-event {eventName} --supervisor {Environment.ProcessId}";
            if (secureAttention is not null)
                arguments += $" --sas-event {sasName}";

            var directory = System.IO.Path.GetDirectoryName(launch.Path)!;
            Process process;
            if (launch.AsService)
            {
                process = Process.GetProcessById(SessionProcess.StartWithOwnToken(session, launch.Path, arguments, directory));
            }
            else
            {
                process = Process.Start(new ProcessStartInfo(launch.Path, arguments) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory })
                    ?? throw new InvalidOperationException($"{launch.Path} did not start.");
            }

            return new Agent(process, stop, secureAttention, session, logFile);
        }
        catch
        {
            stop.Dispose();
            secureAttention?.Dispose();
            throw;
        }
    }

    /// <summary>Asks the agent to stop and waits for it, ending it after a timeout.</summary>
    public void Stop()
    {
        _stop.Set();
        if (!_process.WaitForExit(StopTimeout))
            _process.Kill();
    }

    public void Dispose()
    {
        _process.Dispose();
        _secureAttentionWait?.Unregister(null);
        _secureAttention?.Dispose();
        _stop.Dispose();
    }
}
