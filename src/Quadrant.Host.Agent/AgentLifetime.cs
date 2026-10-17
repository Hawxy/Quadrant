using Microsoft.Win32.SafeHandles;
using Quadrant.Transport.Hosting;

namespace Quadrant.Host.Agent;

/// <summary>
/// What ends an agent run: Ctrl+C, the service's named stop event, the agent's own stop event (which the app on
/// this PC signals), or the service process exiting. The app starts the agent so that Windows ends it with the app. The agent's own pair event asks it to open pairing. Also sends
/// output to a log file when the agent runs without a console, and holds the service's event for Ctrl+Alt+Del.
/// </summary>
internal sealed class AgentLifetime : IDisposable
{
    public const string Usage = "--log FILE --stop-event NAME --pair-event NAME --sas-event NAME --supervisor PID";

    private readonly CancellationTokenSource _cancellation = new();
    private readonly List<EventWaitHandle> _events = [];
    private volatile bool _stoppedByService;

    public string? LogFile { get; set; }

    public string? StopEvent { get; set; }

    /// <summary>The service's event that opens pairing, for the app at the console, which cannot open the agent's own.</summary>
    public string? PairEvent { get; set; }

    public string? SasEventName { get; set; }

    public int Supervisor { get; set; }

    public bool IsStopping => _cancellation.IsCancellationRequested;

    /// <summary>The service stopped the agent, or went away: it moves the agent when the console session changes, so clients should reconnect.</summary>
    public bool StoppedByService => _stoppedByService;

    /// <summary>Signalled to have the service press Ctrl+Alt+Del, which only a service can; null when no service started the agent.</summary>
    public EventWaitHandle? SecureAttention { get; private set; }

    /// <summary>The app on this PC asked for pairing to open; raised on a background thread.</summary>
    public event Action? PairRequested;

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
            case "--pair-event": PairEvent = value; return true;
            case "--sas-event": SasEventName = value; return true;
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

        // The app on this PC signals the agent's own events; the service signals the ones it passed in.
        _events.Add(new EventWaitHandle(false, EventResetMode.AutoReset, LocalHost.PairEventName(Environment.ProcessId)));
        if (PairEvent is not null)
            _events.Add(EventWaitHandle.OpenExisting(PairEvent));

        var pairEvents = _events.Count;
        _events.Add(new EventWaitHandle(false, EventResetMode.ManualReset, LocalHost.StopEventName(Environment.ProcessId)));
        var serviceStop = StopEvent is null ? null : EventWaitHandle.OpenExisting(StopEvent);
        if (serviceStop is not null)
            _events.Add(serviceStop);

        if (SasEventName is not null)
            SecureAttention = EventWaitHandle.OpenExisting(SasEventName);

        var handles = _events.ToArray<WaitHandle>();
        new Thread(() =>
        {
            int signalled;
            while ((signalled = WaitHandle.WaitAny(handles)) < pairEvents)
                PairRequested?.Invoke();

            _stoppedByService = handles[signalled] == serviceStop;
            Stop();
        }) { IsBackground = true, Name = "Control events" }.Start();

        // If the service dies, the agent stops too, including when it is gone before the agent got this far.
        if (Supervisor != 0)
        {
            if (!SafeProcessHandle.TryOpen(Supervisor, out var supervisor))
            {
                Console.WriteLine("The service that started the agent has exited; stopping.");
                _stoppedByService = true;
                Stop();
                return;
            }

            new Thread(() =>
            {
                using (supervisor)
                    supervisor.WaitForExit();

                Console.WriteLine("The service that started the agent exited; stopping.");
                _stoppedByService = true;
                Stop();
            }) { IsBackground = true, Name = "Supervisor watch" }.Start();
        }
    }

    /// <summary>Waits up to the timeout; true when the agent should stop.</summary>
    public bool Wait(int milliseconds) => _cancellation.Token.WaitHandle.WaitOne(milliseconds);

    public void Stop() => _cancellation.Cancel();

    public void Dispose()
    {
        _cancellation.Dispose();
        SecureAttention?.Dispose();
        foreach (var handle in _events)
            handle.Dispose();
    }
}
