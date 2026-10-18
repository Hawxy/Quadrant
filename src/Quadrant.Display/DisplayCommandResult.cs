using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Quadrant.Display;

/// <summary>
/// How the elevated <c>display</c> command reports to the app that started it: an exit code, and the outcome and
/// message in a file the app names, since an elevated process's output cannot be read.
/// </summary>
public static class DisplayCommandResult
{
    public const int Succeeded = 0;
    public const int Failed = 1;
    public const int NotElevated = 2;
    public const int Reverted = 3;
    public const int Refused = 4;

    public static int ExitCode(DisplayChangeResult result) => result.Outcome switch
    {
        DisplayChangeOutcome.Reverted => Reverted,
        DisplayChangeOutcome.Refused => Refused,
        _ => Succeeded,
    };

    public static void Write(string path, DisplayChangeResult result) => File.WriteAllLines(path, [result.Outcome.ToString(), result.Message]);

    /// <summary>The result written to <paramref name="path"/>, or one made from the exit code when there is none.</summary>
    public static DisplayChangeResult Read(string path, int exitCode)
    {
        try
        {
            if (File.ReadAllLines(path) is [var outcome, var message, ..] && Enum.TryParse<DisplayChangeOutcome>(outcome, out var parsed))
                return new DisplayChangeResult(parsed, message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        return exitCode switch
        {
            Succeeded => new DisplayChangeResult(DisplayChangeOutcome.Kept, "Done."),
            NotElevated => new DisplayChangeResult(DisplayChangeOutcome.Refused, "Changing a display's EDID needs an administrator."),
            _ => new DisplayChangeResult(DisplayChangeOutcome.Refused, $"The display change failed with code {exitCode}."),
        };
    }

    /// <summary>
    /// Waits for a <c>display</c> command started with <c>--result <paramref name="resultFile"/></c> to end and reads
    /// its result, calling <paramref name="whenReady"/>'s callback if it signals the ready event first. A command still
    /// running after <paramref name="timeout"/> is ended.
    /// </summary>
    public static async Task<DisplayChangeResult> FollowAsync(SafeProcessHandle process, string resultFile, TimeSpan timeout, (WaitHandle Ready, Func<Task> OnReady)? whenReady = null)
    {
        using var timer = new CancellationTokenSource(timeout);
        try
        {
            var exited = process.WaitForExitOrKillOnCancellationAsync(timer.Token);
            if (whenReady is var (ready, onReady) && await SignalledAsync(ready, exited).ConfigureAwait(false))
                await onReady().ConfigureAwait(false);

            return Read(resultFile, (await exited.ConfigureAwait(false)).ExitCode);
        }
        finally
        {
            File.Delete(resultFile);
        }
    }

    /// <summary>Whether <paramref name="ready"/> is signalled before <paramref name="exited"/> completes.</summary>
    private static async Task<bool> SignalledAsync(WaitHandle ready, Task exited)
    {
        var signalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = ThreadPool.RegisterWaitForSingleObject(ready, (_, _) => signalled.TrySetResult(), null, Timeout.Infinite, executeOnlyOnce: true);
        try
        {
            return await Task.WhenAny(signalled.Task, exited).ConfigureAwait(false) == signalled.Task;
        }
        finally
        {
            wait.Unregister(null);
        }
    }
}

/// <summary>The <c>display</c> commands the app and the service start, as argument lists.</summary>
public static class DisplayCommandLine
{
    public static List<string> Set(string instanceId, DisplayMode mode, string? name)
    {
        List<string> args = ["display", "set", instanceId, mode.ToString(), "--restart", "adapter"];
        if (name is { Length: > 0 })
            args.AddRange(["--name", name]);

        return args;
    }

    public static List<string> Clear(string instanceId) => ["display", "clear", instanceId, "--restart", "adapter"];

    /// <summary>One command line from the arguments, quoted as the C runtime splits it again.</summary>
    public static string Join(IEnumerable<string> args) => string.Join(' ', args.Select(Quote));

    private static string Quote(string arg)
    {
        if (arg.Length > 0 && !arg.Any(c => c is ' ' or '\t' or '"'))
            return arg;

        var quoted = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }

            // Backslashes before a quote are escaped, and so is the quote; elsewhere they stand as they are.
            quoted.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes).Append(c);
            backslashes = 0;
        }

        return quoted.Append('\\', backslashes * 2).Append('"').ToString();
    }
}

/// <summary>
/// The two named events through which a <c>display set</c> started with <c>--ready-event</c> and
/// <c>--confirm-event</c> says the displays run the new mode, and hears whether to keep it.
/// </summary>
public sealed class DisplayConfirmEvents : IDisposable
{
    /// <param name="scope">Global for a command in another session than its starter, otherwise Local.</param>
    public DisplayConfirmEvents(string scope)
    {
        var id = Guid.NewGuid().ToString("N");
        ReadyName = $@"{scope}\QuadrantDisplayReady-{id}";
        KeepName = $@"{scope}\QuadrantDisplayKeep-{id}";
        Ready = new EventWaitHandle(false, EventResetMode.ManualReset, ReadyName);
        Keep = new EventWaitHandle(false, EventResetMode.ManualReset, KeepName);
    }

    public string ReadyName { get; }

    public string KeepName { get; }

    public EventWaitHandle Ready { get; }

    public EventWaitHandle Keep { get; }

    public void AddTo(List<string> args) => args.AddRange(["--ready-event", ReadyName, "--confirm-event", KeepName]);

    public void Dispose()
    {
        Ready.Dispose();
        Keep.Dispose();
    }
}
