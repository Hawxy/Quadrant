using Microsoft.Extensions.Logging;
using Quadrant.Display;
using Quadrant.Interop;
using Quadrant.Transport.Hosting;
using Quadrant.Transport.Security;

namespace Quadrant.Host.Service;

/// <summary>
/// Display changes the app at the console asks the service for, one at a time. Display configuration calls see no
/// monitors from session 0, so each change runs this exe's <c>display</c> command as SYSTEM in the console session,
/// with all of <see cref="DisplayChange"/>'s rules. The app follows it through <see cref="Current"/> and confirms it
/// with <see cref="Confirm"/>.
/// </summary>
internal sealed partial class DisplayTrials(ILogger logger)
{
    private static readonly TimeSpan ChildTimeout = TimeSpan.FromMinutes(2);

    private readonly Lock _lock = new();
    private DisplayTrial? _current;
    private EventWaitHandle? _keep;
    private int _nextId;

    public DisplayTrial? Current
    {
        get
        {
            lock (_lock)
                return _current;
        }
    }

    /// <exception cref="HostServiceException">The mode is invalid, no one is at the console, or another change runs.</exception>
    public void Set(string instanceId, DisplayMode mode, string? name)
    {
        if (mode.Problem() is { } problem)
            throw new HostServiceException(problem, unreachable: false);

        Start(instanceId, DisplayCommandLine.Set(instanceId, mode, name), confirmable: true);
    }

    /// <exception cref="HostServiceException">No one is at the console, or another change runs.</exception>
    public void Clear(string instanceId) => Start(instanceId, DisplayCommandLine.Clear(instanceId), confirmable: false);

    public void Confirm(int trialId)
    {
        lock (_lock)
        {
            if (_current is { State: DisplayTrialState.AwaitingConfirmation } current && current.Id == trialId)
                _keep?.Set();
        }
    }

    /// <summary>Puts back trials a crash left behind, in the console session, once the service starts.</summary>
    public void Recover()
    {
        if (SessionProcess.ActiveConsoleSession() is not { } session)
            return;

        try
        {
            var store = new RegistryEdidStore();
            var now = DateTimeOffset.UtcNow;
            if (!store.Overridden().Any(id => store.ReadPending(id)?.Deadline <= now))
                return;

            using var process = SessionProcess.StartWithOwnToken(session, Environment.ProcessPath!, "display recover", AppContext.BaseDirectory);
            process.WaitForExitOrKillOnTimeout(ChildTimeout);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.RecoverFailed(logger, e);
        }
    }

    private void Start(string instanceId, List<string> args, bool confirmable)
    {
        if (!DisplayTarget.IsMonitorInstance(instanceId))
            throw new HostServiceException($"{instanceId} is not a monitor.", unreachable: false);

        if (SessionProcess.ActiveConsoleSession() is not { } session)
            throw new HostServiceException("No one is signed in at this PC's screen.", unreachable: false);

        DisplayTrial trial;
        lock (_lock)
        {
            if (_current?.State is DisplayTrialState.Applying or DisplayTrialState.AwaitingConfirmation)
                throw new HostServiceException("Another display change is still running.", unreachable: false);

            _current = trial = new DisplayTrial(++_nextId, instanceId, DisplayTrialState.Applying, null);
        }

        _ = Task.Run(() => RunAsync(trial, session, args, confirmable));
    }

    private async Task RunAsync(DisplayTrial trial, uint session, List<string> args, bool confirmable)
    {
        var resultFile = Path.Combine(SecureDirectory.Prepare(HostService.DataDirectory), $"display-{Guid.NewGuid():N}.txt");
        using var events = confirmable ? new DisplayConfirmEvents("Global") : null;
        events?.AddTo(args);
        args.AddRange(["--result", resultFile]);
        DisplayChangeResult result;
        try
        {
            var arguments = DisplayCommandLine.Join(args);
            Log.Starting(logger, trial.InstanceId, arguments);
            using var process = SessionProcess.StartWithOwnToken(session, Environment.ProcessPath!, arguments, AppContext.BaseDirectory);
            result = await DisplayCommandResult.FollowAsync(process, resultFile, ChildTimeout, events is null ? null : (events.Ready, () =>
            {
                lock (_lock)
                {
                    _keep = events.Keep;
                    _current = trial with { State = DisplayTrialState.AwaitingConfirmation };
                }

                return Task.CompletedTask;
            })).ConfigureAwait(false);
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            result = new DisplayChangeResult(DisplayChangeOutcome.Refused, $"Could not start the display change: {e.Message}");
        }
        finally
        {
            lock (_lock)
                _keep = null;
        }

        Log.Finished(logger, trial.InstanceId, result.Outcome, result.Message);
        lock (_lock)
            _current = trial with { State = StateOf(result.Outcome), Message = result.Message };
    }

    private static DisplayTrialState StateOf(DisplayChangeOutcome outcome) => outcome switch
    {
        DisplayChangeOutcome.Kept or DisplayChangeOutcome.Unchanged => DisplayTrialState.Kept,
        DisplayChangeOutcome.Reverted => DisplayTrialState.Reverted,
        _ => DisplayTrialState.Refused,
    };

    private static partial class Log
    {
        [LoggerMessage(LogLevel.Information, "Changing display {InstanceId}: {Arguments}")]
        public static partial void Starting(ILogger logger, string instanceId, string arguments);

        [LoggerMessage(LogLevel.Information, "Display {InstanceId}: {Outcome}, {Message}")]
        public static partial void Finished(ILogger logger, string instanceId, DisplayChangeOutcome outcome, string message);

        [LoggerMessage(LogLevel.Error, "Could not recover display changes left on trial")]
        public static partial void RecoverFailed(ILogger logger, Exception exception);
    }
}
