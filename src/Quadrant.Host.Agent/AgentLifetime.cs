namespace Quadrant.Host.Agent;

/// <summary>
/// What ends an agent run: Ctrl+C, the service's named stop event, or the service process exiting. Also sends
/// output to a log file when the service starts the agent without a console.
/// </summary>
internal sealed class AgentLifetime : IDisposable
{
    public const string Usage = "--log FILE --stop-event NAME --supervisor PID";

    private readonly CancellationTokenSource _cancellation = new();

    public string? LogFile { get; set; }

    public string? StopEvent { get; set; }

    public int Supervisor { get; set; }

    public bool IsStopping => _cancellation.IsCancellationRequested;

    /// <summary>Cancelled when the agent should stop.</summary>
    public CancellationToken Token => _cancellation.Token;

    /// <summary>
    /// Parses "--name value" pairs: lifetime and <paramref name="encoder"/> options, then the command's own through
    /// <paramref name="option"/>. Prints the problem and <paramref name="usage"/> when one is missing or unknown.
    /// </summary>
    public bool TryParse(ReadOnlySpan<string> args, EncoderOptions encoder, string usage, Func<string, string, bool> option)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var name = args[i];
            if (i + 1 >= args.Length)
            {
                Console.Error.WriteLine($"Missing value for {name}. {usage}");
                return false;
            }

            var value = args[++i];
            if (!TryParse(name, value) && !encoder.TryParse(name, value) && !option(name, value))
            {
                Console.Error.WriteLine($"Unknown option {name} {value}. {usage}");
                return false;
            }
        }

        return true;
    }

    private bool TryParse(string name, string value)
    {
        switch (name)
        {
            case "--log": LogFile = value; return true;
            case "--stop-event": StopEvent = value; return true;
            case "--supervisor": Supervisor = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); return true;
            default: return false;
        }
    }

    public void Start()
    {
        // Started by the service there is no console, so output goes to a log file.
        if (LogFile is not null)
        {
            var log = new StreamWriter(new FileStream(LogFile, FileMode.Append, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
            Console.SetOut(log);
            Console.SetError(log);
        }

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            Stop();
        };

        // The service stops the agent by signalling a named event; if the service itself dies, the agent stops too.
        if (StopEvent is not null)
        {
            var stopEvent = EventWaitHandle.OpenExisting(StopEvent);
            new Thread(() =>
            {
                stopEvent.WaitOne();
                Stop();
            }) { IsBackground = true, Name = "Stop event" }.Start();
        }

        if (Supervisor != 0)
        {
            var supervisor = System.Diagnostics.Process.GetProcessById(Supervisor);
            new Thread(() =>
            {
                supervisor.WaitForExit();
                Console.WriteLine("The supervising service exited; stopping.");
                Stop();
            }) { IsBackground = true, Name = "Supervisor watch" }.Start();
        }
    }

    /// <summary>Waits up to the timeout; true when the agent should stop.</summary>
    public bool Wait(int milliseconds) => _cancellation.Token.WaitHandle.WaitOne(milliseconds);

    public void Stop() => _cancellation.Cancel();

    public void Dispose() => _cancellation.Dispose();
}
