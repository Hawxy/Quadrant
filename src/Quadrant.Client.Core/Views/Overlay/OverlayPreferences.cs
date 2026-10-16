namespace Quadrant.Client.Views.Overlay;

internal readonly record struct ButtonPlacement(ButtonEdge Edge, float Offset);

/// <summary>
/// Where the overlay's button sits and what the overlay shows. Every stream window of the process reads the same
/// <see cref="Shared"/> instance live, so a change in one window shows in all of them. Any thread.
/// </summary>
internal sealed class OverlayPreferences
{
    private readonly Lock _lock = new();
    private ButtonPlacement _button = new(ButtonEdge.Top, 0);
    private volatile bool _buttonHidden;
    private volatile MetricsMode _metrics;
    private int _version;

    public static OverlayPreferences Shared { get; } = new();

    public ButtonPlacement Button
    {
        get
        {
            lock (_lock)
                return _button;
        }
        set
        {
            lock (_lock)
                _button = value;

            Interlocked.Increment(ref _version);
        }
    }

    public bool ButtonHidden
    {
        get => _buttonHidden;
        set
        {
            _buttonHidden = value;
            Interlocked.Increment(ref _version);
        }
    }

    public MetricsMode Metrics
    {
        get => _metrics;
        set
        {
            _metrics = value;
            Interlocked.Increment(ref _version);
        }
    }

    /// <summary>Changes on every change above, so a window can tell it needs drawing again.</summary>
    public int Version => Volatile.Read(ref _version);
}
