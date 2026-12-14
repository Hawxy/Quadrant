using System.Diagnostics;
using Quadrant.Client.Video;
using Quadrant.Client.Views.Overlay;
using Quadrant.Codec.Av1;
using Quadrant.Core.Metrics;
using Quadrant.Core.Threading;
using Quadrant.Gpu;
using Quadrant.Interop;
using Quadrant.Protocol;
using Quadrant.Transport.Control;
using Quadrant.Transport.Media;

namespace Quadrant.Client.Views;

/// <summary>What a stream view needs from its session. Menu actions arrive on the view's window thread.</summary>
internal interface IStreamViewHost
{
    IReadOnlyList<MonitorInfo> Monitors { get; }

    int ViewCount { get; }

    /// <summary>The ceiling for all streams together.</summary>
    double MaxMbps { get; }

    /// <summary>The view dropped a frame, so the host must send a key frame; called on the media thread.</summary>
    void RequestKeyFrame(byte stream, long droppedFrame);

    void OnViewClosed(StreamView view);

    void OnDisconnectRequested();

    /// <summary>Another window of the session shows the monitor.</summary>
    bool IsShownElsewhere(string monitorId, StreamView except);

    void SwitchDisplay(StreamView view, string monitorId);

    void AddDisplay(string monitorId);

    void SetMaxMbps(double mbps);

    /// <summary>Ctrl+Alt+Del on the host.</summary>
    void SendSecureAttention();

    /// <summary>A window of the session became the active window; called on its window thread.</summary>
    void OnViewActivated();

    VideoReassembler.Counters? Counters(byte stream);
}

/// <param name="HostPresentToShownP50">From the host's desktop present to this client's present, in microseconds (host clock).</param>
/// <param name="ReceivedToShownP50">From the complete frame arriving to its present here: queueing, decode and present.</param>
/// <param name="EncodeP50">On the host, from its desktop present to the encoded frame: capture, conversion and encoding.</param>
/// <param name="NetworkP50">From the encoded frame on the host to the complete frame here: sending, the network and FEC repair.</param>
public readonly record struct ViewStats(
    double FramesPerSecond,
    long DecodeP50,
    long DecodeP99,
    long ReceivedToShownP50,
    long HostPresentToShownP50,
    long HostPresentToShownP99,
    long FramesDropped,
    long EncodeP50,
    long NetworkP50,
    double Mbps,
    double PacketLossPercent,
    long FramesRepaired);

/// <summary>
/// One window on screen and the stream it shows: a <see cref="StreamWindow"/>, plus a render thread that decodes each
/// frame as it arrives and presents the newest, with the <see cref="StreamOverlay"/> drawn on top. When the host
/// replaces the stream (a switch of monitor, a mode change) the window stays and shows the new one. Frames are copied
/// off the media thread into a small pool. If the render thread falls so far behind that the pool runs out, frames
/// are dropped until the next key frame, which the view asks for.
/// </summary>
public sealed class StreamView : IStreamWindowEvents, IDisposable
{
    private const int PoolSize = 16;

    // Half a minute of retries, as long as a driver update can take.
    private const int MaxRecoveries = 60;
    private static readonly long KeyFrameRetry = Stopwatch.Frequency / 10;
    private static readonly TimeSpan NoticeTime = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan RecoveryInterval = TimeSpan.FromMilliseconds(500);
    private static readonly int[] BitrateChoices = [10, 20, 30, 50, 80, 100, 150, 200, 300, 500];

    private readonly GpuAdapter _adapter;
    private readonly ClockSync _clock;
    private readonly IStreamViewHost _host;
    private readonly StreamWindow _window;
    private readonly StreamOverlay _overlay;
    private readonly SpscRing<PendingFrame> _ready = new(PoolSize);
    private readonly SpscRing<PendingFrame> _free = new(PoolSize);
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _renderThread;
    private readonly LatencyHistogram _decode = new();
    private readonly LatencyHistogram _receivedToShown = new();
    private readonly LatencyHistogram _hostToShown = new();
    private readonly LatencyHistogram _encode = new();
    private readonly LatencyHistogram _network = new();
    private readonly Lock _statsLock = new();
    private volatile StreamStarted _started;
    private volatile string _title;
    private StreamStarted? _pendingAttach;
    private ViewStats _latest;
    private volatile bool _stopping;
    private int _disposed;
    private int _resizeWidth;
    private int _resizeHeight;
    private int _resizePending;
    private bool _dropUntilKeyFrame;
    private long _lastKeyFrameRequest;
    private long _dropped;

    internal StreamView(StreamStarted started, string title, GpuAdapter adapter, InputSender input, ClockSync clock, CursorCache cursors, IStreamViewHost host)
    {
        _started = started;
        _title = title;
        _adapter = adapter;
        _clock = clock;
        _host = host;
        for (var i = 0; i < PoolSize; i++)
            _free.TryEnqueue(new PendingFrame());

        _overlay = new StreamOverlay(OverlayPreferences.Shared, BuildMenu, () => _wake.Set());
        _window = new StreamWindow(started.StreamId, title, (int)started.Width, (int)started.Height, input, this, _overlay, cursors);
        (_resizeWidth, _resizeHeight) = _window.InitialClientSize;
        _renderThread = new Thread(Render) { Name = $"Stream render {started.StreamId}", IsBackground = true };
        _renderThread.Start();
    }

    /// <summary>The stream the window shows now.</summary>
    public StreamStarted Started => _started;

    /// <summary>The last second's statistics.</summary>
    public ViewStats Latest
    {
        get
        {
            lock (_statsLock)
                return _latest;
        }
    }

    internal StreamWindow Window => _window;

    /// <summary>Receives the frames of one stream; frames of a stream the view no longer shows are ignored.</summary>
    internal IVideoFrameSink SinkFor(byte stream) => new StreamSink(this, stream);

    /// <summary>Shows the stream that replaces the current one; any thread.</summary>
    internal void Attach(StreamStarted started, string title)
    {
        _started = started;
        _title = title;
        _window.SetVideo(started.StreamId, (int)started.Width, (int)started.Height);
        _window.SetTitle(title);
        Volatile.Write(ref _pendingAttach, started);
        _overlay.ShowNotice(title, TimeSpan.FromSeconds(2));
        _wake.Set();
    }

    /// <summary>A line for the user over the picture; any thread.</summary>
    internal void ShowNotice(string text) => _overlay.ShowNotice(text, NoticeTime);

    /// <summary>A line for the user that stays for <paramref name="duration"/> unless another replaces it; any thread.</summary>
    internal void ShowNotice(string text, TimeSpan duration) => _overlay.ShowNotice(text, duration);

    /// <param name="id">The host's cursor id; 0 shows the default cursor.</param>
    public void SetHostCursor(uint id, bool visible) => _window.SetHostCursor(id, visible);

    /// <summary>Called on the media receive thread.</summary>
    private void OnFrame(byte stream, in ReceivedFrame frame, ReadOnlySpan<byte> temporalUnit)
    {
        if (stream != _started.StreamId)
            return;

        // A frame predicting from a dropped frame would decode into garbage.
        if (_dropUntilKeyFrame && !frame.Info.IsKeyFrame)
        {
            RequestKeyFrame(stream, frame.Index, frame.CompleteTimestamp);
            return;
        }

        if (!_free.TryDequeue(out var pending))
        {
            _dropUntilKeyFrame = true;
            Interlocked.Increment(ref _dropped);
            RequestKeyFrame(stream, frame.Index, frame.CompleteTimestamp);
            return;
        }

        _dropUntilKeyFrame = false;
        pending.Set(stream, frame, temporalUnit);
        _ready.TryEnqueue(pending);
        _wake.Set();
    }

    private void RequestKeyFrame(byte stream, long frame, long now)
    {
        if (now - _lastKeyFrameRequest < KeyFrameRetry)
            return;

        _lastKeyFrameRequest = now;
        _host.RequestKeyFrame(stream, frame);
    }

    /// <summary>
    /// Runs the render loop. When the graphics device is lost (a driver reset, update or crash), the presenter and
    /// decoder are made again on the adapter as it is enumerated now, and the host is asked for a key frame.
    /// </summary>
    private void Render()
    {
        using var mmcss = MmcssScope.Enter("Games");
        GpuAdapter? recovered = null;
        var recoveries = 0;
        while (!_stopping)
        {
            VideoPresenter? presenter = null;
            MfAv1Decoder? decoder = null;
            try
            {
                if (recoveries > 0)
                {
                    recovered?.Dispose();
                    recovered = null;
                    recovered = GpuAdapter.FirstHardware();
                }

                var started = _started;
                Volatile.Write(ref _pendingAttach, null);
                presenter = new VideoPresenter(recovered ?? _adapter, _window.Handle, started.Width, started.Height, (uint)Volatile.Read(ref _resizeWidth), (uint)Volatile.Read(ref _resizeHeight));
                decoder = new MfAv1Decoder(presenter.Device, started.Width, started.Height);
                presenter.PresentBlank(_overlay);
                if (recoveries > 0)
                {
                    // The new decoder has no reference frames. A loss after every frame the host has sent so far makes it send a key frame.
                    _dropUntilKeyFrame = true;
                    _host.RequestKeyFrame(started.StreamId, long.MaxValue);
                    ShowNotice("The graphics driver restarted.");
                    recoveries = 0;
                }

                RenderLoop(presenter, ref decoder);
                break;
            }
            catch (Exception e) when (!_stopping && (recoveries > 0 || DeviceLost(e, presenter)) && recoveries < MaxRecoveries)
            {
                // While the driver restarts, creating the device fails in other ways too, so retries take any error.
                if (recoveries++ == 0)
                    Console.Error.WriteLine($"[#{_started.StreamId}] The graphics device was lost; making a new one.");
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"[#{_started.StreamId}] The stream view stopped: {e}");
                _window.SetTitle($"{_title}: {e.Message}");
                break;
            }
            finally
            {
                decoder?.Dispose();
                presenter?.Dispose();
            }

            Thread.Sleep(RecoveryInterval);
        }

        recovered?.Dispose();
    }

    private static bool DeviceLost(Exception e, VideoPresenter? presenter) => DeviceLoss.IsLost(e) || presenter?.DeviceLost == true;

    private void RenderLoop(VideoPresenter presenter, ref MfAv1Decoder decoder)
    {
        var windowStart = Stopwatch.GetTimestamp();
        var windowFrames = 0;
        var counters = default(VideoReassembler.Counters);
        var countersStream = -1;
        while (!_stopping)
        {
            _wake.WaitOne(100);
            var redraw = _overlay.TakeRedraw();
            var stream = _started.StreamId;
            if (Interlocked.Exchange(ref _pendingAttach, null) is { } next)
            {
                // A new stream needs a decoder of its own size; until its first picture the window shows black.
                decoder.Dispose();
                decoder = null!;
                presenter.SetVideoSize(next.Width, next.Height);
                decoder = new MfAv1Decoder(presenter.Device, next.Width, next.Height);
                redraw = true;
            }

            if (Interlocked.Exchange(ref _resizePending, 0) != 0)
            {
                presenter.Resize((uint)Volatile.Read(ref _resizeWidth), (uint)Volatile.Read(ref _resizeHeight));
                redraw = true;
            }

            var newest = default(ReceivedFrame);
            var picture = default(DecodedPicture);
            var decoded = false;
            while (_ready.TryDequeue(out var pending))
            {
                if (pending.Stream == stream)
                {
                    var start = Stopwatch.GetTimestamp();
                    try
                    {
                        if (decoder.Decode(pending.Data.AsSpan(0, pending.Length), pending.Frame.Index, out var decodedPicture))
                            (picture, decoded, newest) = (decodedPicture, true, pending.Frame);
                    }
                    catch (Exception e) when (!DeviceLost(e, presenter))
                    {
                        Console.Error.WriteLine($"[#{stream}] Decode failed: {e.Message}");
                        decoder.Flush();
                        decoded = false;
                        _host.RequestKeyFrame(stream, pending.Frame.Index);
                    }
                    catch
                    {
                        _free.TryEnqueue(pending);
                        throw;
                    }

                    _decode.RecordTicks(Stopwatch.GetTimestamp() - start);
                    RecordHostTimes(pending.Frame);
                }

                _free.TryEnqueue(pending);
            }

            var now = Stopwatch.GetTimestamp();
            if (decoded)
            {
                presenter.Present(picture, _overlay);
                now = Stopwatch.GetTimestamp();
                windowFrames++;
                _receivedToShown.RecordTicks(now - newest.CompleteTimestamp);
                if (_clock.Synced)
                    _hostToShown.RecordMicroseconds(WireClock.ToMicros(now) + _clock.OffsetMicros - newest.Info.PresentMicros);
            }
            else if (redraw)
            {
                // The host sends nothing while its monitor is idle, so overlay changes present the last picture again.
                if (decoder.TryGetPicture(out var last))
                    presenter.Present(last, _overlay);
                else
                    presenter.PresentBlank(_overlay);
            }

            if (now - windowStart >= Stopwatch.Frequency)
            {
                var latest = _host.Counters(stream) ?? default;
                var delta = countersStream == stream ? latest - counters : default;
                (counters, countersStream) = (latest, stream);
                var seconds = (double)(now - windowStart) / Stopwatch.Frequency;
                Publish(windowFrames / seconds, seconds, delta);
                windowStart = now;
                windowFrames = 0;
            }
        }
    }

    private void RecordHostTimes(in ReceivedFrame frame)
    {
        _encode.RecordMicroseconds(frame.Info.OutputMicros - frame.Info.PresentMicros);
        if (_clock.Synced)
            _network.RecordMicroseconds(WireClock.ToMicros(frame.CompleteTimestamp) + _clock.OffsetMicros - frame.Info.OutputMicros);
    }

    /// <summary>Publishes the last second, while the host's monitor is idle too, so the figures never go stale.</summary>
    private void Publish(double framesPerSecond, double seconds, in VideoReassembler.Counters delta)
    {
        var sent = delta.Packets + delta.PacketsLost;
        var stats = new ViewStats(
            framesPerSecond,
            _decode.PercentileMicroseconds(50),
            _decode.PercentileMicroseconds(99),
            _receivedToShown.PercentileMicroseconds(50),
            _hostToShown.PercentileMicroseconds(50),
            _hostToShown.PercentileMicroseconds(99),
            Interlocked.Read(ref _dropped),
            _encode.PercentileMicroseconds(50),
            _network.PercentileMicroseconds(50),
            delta.Bytes * 8 / 1e6 / seconds,
            sent > 0 ? 100.0 * delta.PacketsLost / sent : 0,
            delta.FramesRepaired);
        lock (_statsLock)
            _latest = stats;

        _decode.Reset();
        _receivedToShown.Reset();
        _hostToShown.Reset();
        _encode.Reset();
        _network.Reset();
        ShowMetrics();

        var latency = stats.HostPresentToShownP50 > 0 ? $", {Ms(stats.HostPresentToShownP50)} ms from the host" : "";
        _window.SetTitle($"{_title}: {framesPerSecond:F0} fps{latency}");
    }

    private static string Ms(long micros) => (micros / 1000.0).ToString("F1");

    /// <summary>Gives the overlay the last second's figures, in the form its metrics mode shows.</summary>
    private void ShowMetrics()
    {
        var mode = _overlay.Metrics;
        if (mode == MetricsMode.Off)
            return;

        var stats = Latest;
        var started = _started;
        var synced = stats.HostPresentToShownP50 > 0;
        var size = $"{started.Width}×{started.Height}";
        var total = synced ? $"{Ms(stats.HostPresentToShownP50)} ms" : "syncing";
        if (mode == MetricsMode.Compact)
        {
            _overlay.SetMetrics([$"{size} · {stats.FramesPerSecond:F0} fps · {stats.Mbps:F1} Mbps · {total}"]);
            return;
        }

        var display = Math.Max(stats.ReceivedToShownP50 - stats.DecodeP50, 0);
        var network = synced ? $"{Ms(stats.NetworkP50)} ms" : "syncing";
        var p99 = synced ? $" (p99 {Ms(stats.HostPresentToShownP99)})" : "";
        _overlay.SetMetrics(
        [
            $"Encode {Ms(stats.EncodeP50)} ms · Network {network} · Decode {stats.DecodeP50 / 1000.0:F2} ms · Display {Ms(display)} ms · Total {total}{p99}",
            $"{size} @ {stats.FramesPerSecond:F0} fps · {stats.Mbps:F1} Mbps · Loss {stats.PacketLossPercent:F1}% · Repaired {stats.FramesRepaired} · Dropped {stats.FramesDropped} · RTT {_clock.RoundTripMicros / 1000.0:F1} ms",
        ]);
    }

    private IReadOnlyList<MenuItem> BuildMenu()
    {
        var fullScreen = _window.IsFullScreen;
        return
        [
            new MenuItem
            {
                Text = fullScreen ? "Exit full screen" : "Full screen", Icon = fullScreen ? "" : "", Hint = "Ctrl+Alt+Shift+F", Invoke = _window.ToggleFullScreen,
            },
            new MenuItem { Text = "Switch display", Icon = "", Submenu = () => DisplayItems(switching: true) },
            new MenuItem { Text = "Add display", Icon = "", Submenu = () => DisplayItems(switching: false) },
            new MenuItem
            {
                Text = _window.CapturesMouse ? "Release mouse" : "Capture mouse", Icon = "", Hint = "Ctrl+Alt+Shift+M", Invoke = _window.ToggleCapture,
            },
            new MenuItem { Text = "Send Ctrl+Alt+Del", Icon = "\uE765", Hint = "Ctrl+Alt+End", Invoke = _host.SendSecureAttention },
            new MenuItem { Text = "Metrics", Icon = "", Submenu = MetricsItems },
            new MenuItem { Text = "Bitrate", Icon = "", Submenu = BitrateItems },
            new MenuItem { Text = "Hide button", Icon = "", Hint = "Ctrl+Alt+Shift+O", Invoke = () => _overlay.SetButtonHidden(true) },
            MenuItem.Separator(),
            new MenuItem { Text = "Close this display", Icon = "", Enabled = _host.ViewCount > 1, Invoke = () => _host.OnViewClosed(this) },
            new MenuItem { Text = "Disconnect", Icon = "", Hint = "Ctrl+Alt+Shift+Q", Danger = true, Invoke = _host.OnDisconnectRequested },
        ];
    }

    private List<MenuItem> DisplayItems(bool switching)
    {
        var current = _started.MonitorId;
        var items = new List<MenuItem>();
        foreach (var monitor in _host.Monitors)
        {
            var id = monitor.Id;
            var open = id == current || _host.IsShownElsewhere(id, this);
            items.Add(new MenuItem
            {
                Text = $"{monitor.DisplayName}{(monitor.IsPrimary ? " (primary)" : "")}",
                Hint = monitor.Mode,
                Checked = switching ? id == current : open,
                Enabled = !open,
                Invoke = switching ? () => _host.SwitchDisplay(this, id) : () => _host.AddDisplay(id),
            });
        }

        return items;
    }

    private List<MenuItem> MetricsItems() =>
    [
        .. new[] { (MetricsMode.Off, "Off"), (MetricsMode.Compact, "Compact"), (MetricsMode.Detailed, "Detailed") }.Select(choice => new MenuItem
        {
            Text = choice.Item2,
            Checked = _overlay.Metrics == choice.Item1,
            Invoke = () =>
            {
                _overlay.Metrics = choice.Item1;
                ShowMetrics();
            },
        }),
    ];

    private List<MenuItem> BitrateItems()
    {
        var current = _host.MaxMbps;
        var items = new List<MenuItem>();
        foreach (var mbps in BitrateChoices)
            items.Add(new MenuItem { Text = $"{mbps} Mbps", Checked = Math.Abs(mbps - current) < 0.5, Invoke = () => _host.SetMaxMbps(mbps) });

        return items;
    }

    void IStreamWindowEvents.OnResized(int width, int height)
    {
        Volatile.Write(ref _resizeWidth, width);
        Volatile.Write(ref _resizeHeight, height);
        Volatile.Write(ref _resizePending, 1);
        _wake.Set();
    }

    void IStreamWindowEvents.OnCloseRequested() => _host.OnViewClosed(this);

    void IStreamWindowEvents.OnDisconnectRequested() => _host.OnDisconnectRequested();

    void IStreamWindowEvents.OnSecureAttentionRequested() => _host.SendSecureAttention();

    void IStreamWindowEvents.OnActivated() => _host.OnViewActivated();

    /// <summary>Stops the render thread, which releases the swap chain, before the window goes. Only the first call does anything.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _stopping = true;
        _wake.Set();
        _renderThread.Join();
        _window.Close();
        _wake.Dispose();
    }

    /// <summary>Tags each frame with its stream, so a replaced stream's last frames are not decoded as the new one's.</summary>
    private sealed class StreamSink(StreamView view, byte stream) : IVideoFrameSink
    {
        public void OnFrame(in ReceivedFrame frame, ReadOnlySpan<byte> temporalUnit) => view.OnFrame(stream, frame, temporalUnit);
    }

    /// <summary>A frame copied off the media thread, reused through the pool.</summary>
    private sealed class PendingFrame
    {
        public byte[] Data = new byte[256 * 1024];
        public int Length;
        public byte Stream;
        public ReceivedFrame Frame;

        public void Set(byte stream, in ReceivedFrame frame, ReadOnlySpan<byte> temporalUnit)
        {
            if (Data.Length < temporalUnit.Length)
                Data = new byte[System.Numerics.BitOperations.RoundUpToPowerOf2((uint)temporalUnit.Length)];

            temporalUnit.CopyTo(Data);
            Length = temporalUnit.Length;
            Stream = stream;
            Frame = frame;
        }
    }
}
