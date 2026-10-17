using System.Net;
using System.Net.Quic;
using System.Security.Cryptography.X509Certificates;
using Quadrant.Client.Views;
using Quadrant.Gpu;
using Quadrant.Protocol;
using Quadrant.Transport.Control;
using Quadrant.Transport.Media;
using Quadrant.Transport.Security;

namespace Quadrant.Client;

public sealed class RemoteSessionOptions
{
    public string ClientName { get; set; } = Environment.MachineName;

    /// <summary>Holds which certificate in the user's store is the client's (identity.txt) and its paired hosts (hosts.txt).</summary>
    public string DataDirectory { get; set; } = DefaultDataDirectory;

    /// <summary>The ceiling for all streams together; the host adapts below it.</summary>
    public double MaxMbps { get; set; } = 100;

    /// <summary>The least parity the host adds, as a percentage of each block's data.</summary>
    public byte FecPercent { get; set; } = 10;

    public ushort MaxDatagram { get; set; } = 1400;

    /// <summary>Opens a window per stream and sends the keyboard and mouse; false only receives.</summary>
    public bool ShowWindows { get; set; } = true;

    /// <summary>Fraction of incoming datagrams to discard on purpose, to test loss handling.</summary>
    public double DropRate { get; set; }

    public static string DefaultDataDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Quadrant", "Client");
}

/// <summary>Receives each stream alongside, or instead of, its window; called on the media receive thread.</summary>
public interface IStreamObserver
{
    IVideoFrameSink? OnStreamStarted(StreamStarted started);

    void OnStreamEnded(byte streamId, string reason);
}

/// <summary>
/// A connection to one host: authenticates (pairing with a PIN when the host is new), lists the host's monitors,
/// then streams the chosen ones, each into its own <see cref="StreamView"/>, with the keyboard and mouse going back.
/// From a window's menu the user can switch it to another monitor, open another monitor, or close it; the session
/// ends when its last window closes.
/// </summary>
public sealed class RemoteSession : IAsyncDisposable, IStreamViewHost
{
    private readonly ClientConnection _connection;
    private readonly RemoteSessionOptions _options;
    private readonly Identity _identity;
    private readonly Lock _lock = new();
    private readonly Dictionary<byte, StreamView> _views = [];
    private readonly CursorCache _cursors = new();
    private readonly CancellationTokenSource _stop = new();
    private ClientMediaChannel? _media;
    private KeyboardRouter? _keyboard;
    private GpuAdapter? _adapter;
    private CursorState _cursor = new(0, true);
    private string? _endReason;
    private double _maxMbps;

    private RemoteSession(ClientConnection connection, RemoteSessionOptions options, Identity identity, IReadOnlyList<MonitorInfo> monitors)
    {
        _connection = connection;
        _options = options;
        _identity = identity;
        _maxMbps = options.MaxMbps;
        Monitors = monitors;
    }

    public string HostName => _connection.HostName;

    public string HostFingerprint => _connection.HostFingerprint;

    /// <summary>True when this connection paired with the host.</summary>
    public bool Paired => _connection.Paired;

    public IPEndPoint RemoteEndPoint => _connection.RemoteEndPoint;

    public IReadOnlyList<MonitorInfo> Monitors { get; }

    public ClockSync Clock { get; } = new();

    /// <summary>The media channel, once <see cref="RunAsync"/> has started streaming.</summary>
    public ClientMediaChannel? Media => _media;

    public IReadOnlyList<StreamView> Views
    {
        get
        {
            lock (_lock)
                return [.. _views.Values];
        }
    }

    /// <summary>The hosts this client has paired with.</summary>
    public static TrustStore PairedHosts(RemoteSessionOptions options) => new(Path.Combine(options.DataDirectory, "hosts.txt"));

    /// <summary>
    /// Connects and authenticates. A host this client has not paired with shows a PIN, and <paramref name="askPin"/>
    /// asks the user for it; without it, such a host throws <see cref="PairingRequiredException"/>.
    /// </summary>
    public static async Task<RemoteSession> ConnectAsync(string host, RemoteSessionOptions options, PinPrompt? askPin, CancellationToken cancellationToken = default)
    {
        var identity = Identity.LoadOrCreate(
            Path.Combine(SecureDirectory.Prepare(options.DataDirectory), "identity.txt"), options.ClientName, StoreLocation.CurrentUser, IdentityRole.Client);
        try
        {
            var connection = await HostConnector.ConnectAsync(host, identity, PairedHosts(options), options.ClientName, askPin, cancellationToken).ConfigureAwait(false);
            try
            {
                var list = await connection.Control.ReceiveAsync<MonitorList>(cancellationToken).ConfigureAwait(false);
                return new RemoteSession(connection, options, identity, list.Monitors);
            }
            catch
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch
        {
            identity.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Streams the given monitors until the host ends the session, the connection drops, a window closes, or
    /// <paramref name="cancellationToken"/> fires. Returns why the session ended.
    /// </summary>
    public async Task<string> RunAsync(IReadOnlyList<string> monitorIds, IStreamObserver? observer = null, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        var token = linked.Token;
        var control = _connection.Control;
        await control.SendAsync(new StartStreams(monitorIds, (uint)(_options.MaxMbps * 1000), _options.FecPercent, _options.MaxDatagram), token).ConfigureAwait(false);
        var started = await control.ReceiveAsync<SessionStarted>(token).ConfigureAwait(false);
        _media = new ClientMediaChannel(RemoteEndPoint.Address, started.MediaPort, started.HostToClientKey, started.ClientToHostKey) { DropRate = _options.DropRate };
        _media.Start();
        if (_options.ShowWindows)
        {
            var adapters = GpuAdapter.EnumerateHardware();
            if (adapters.Count == 0)
                throw new NotSupportedException("This machine has no hardware graphics adapter to decode on.");

            _adapter = adapters[0];
            foreach (var other in adapters.Skip(1))
                other.Dispose();

            _keyboard = new KeyboardRouter(_media.Input);
        }

        var pinger = ClockSync.PingAsync(control, token);
        try
        {
            while (true)
            {
                var message = await control.ReceiveAsync(token).ConfigureAwait(false);
                switch (message)
                {
                    case StreamStarted stream:
                        OpenStream(stream, observer);
                        break;
                    case StreamEnded ended:
                        EndStream(ended);
                        observer?.OnStreamEnded(ended.StreamId, ended.Reason);
                        break;
                    case Notice notice:
                        foreach (var view in Views)
                            view.ShowNotice(notice.Message);

                        break;
                    case Pong pong:
                        Clock.OnPong(pong.ClientMicros, pong.HostMicros, WireClock.Now);
                        break;
                    case CursorShape shape:
                        _cursors.Add(shape);
                        break;
                    case CursorState state:
                        ApplyCursor(state);
                        break;
                    case ErrorMessage error:
                        return $"The host ended the session: {error.Message}";
                }
            }
        }
        catch (OperationCanceledException)
        {
            return _endReason ?? "Disconnected.";
        }
        catch (Exception e) when (e is QuicException or EndOfStreamException or IOException)
        {
            return $"The connection closed: {e.Message}";
        }
        finally
        {
            await linked.CancelAsync().ConfigureAwait(false);
            await pinger.ConfigureAwait(false);
        }
    }

    /// <summary>Ends <see cref="RunAsync"/>; any thread.</summary>
    public void Disconnect(string reason = "Disconnected.")
    {
        _endReason ??= reason;
        _stop.Cancel();
    }

    /// <summary>Opens a window for a new stream, or points the waiting window of the stream it replaces at it.</summary>
    private void OpenStream(StreamStarted started, IStreamObserver? observer)
    {
        var sinks = new List<IVideoFrameSink>(2);
        if (observer?.OnStreamStarted(started) is { } observed)
            sinks.Add(observed);

        if (_options.ShowWindows)
        {
            var title = Title(started.MonitorId);
            StreamView? view = null;
            lock (_lock)
            {
                if (started.ReplacesStream >= 0 && _views.Remove((byte)started.ReplacesStream, out view))
                    _views[started.StreamId] = view;
            }

            if (view is not null)
            {
                view.Attach(started, title);
            }
            else
            {
                view = new StreamView(started, title, _adapter!, _media!.Input, Clock, this);
                lock (_lock)
                    _views[started.StreamId] = view;

                _keyboard!.Add(view.Window);
                var cursor = _cursor;
                view.SetHostCursor(_cursors.Get(cursor.Id), cursor.Visible);
            }

            sinks.Add(view.SinkFor(started.StreamId));
        }

        _media!.AddStream(started.StreamId, sinks.Count == 1 ? sinks[0] : new FanOutSink(sinks));
    }

    /// <summary>
    /// Stops receiving a stream. Its window waits for the replacement when one follows; otherwise the window closes,
    /// and with the last window the session ends.
    /// </summary>
    private void EndStream(StreamEnded ended)
    {
        _media?.RemoveStream(ended.StreamId);
        StreamView? view;
        lock (_lock)
        {
            if (ended.Replaced)
                _views.TryGetValue(ended.StreamId, out view);
            else
                _views.Remove(ended.StreamId, out view);
        }

        if (view is null)
            return;

        if (ended.Replaced)
        {
            view.ShowNotice(ended.Reason);
            return;
        }

        CloseView(view);
        if (_options.ShowWindows && ViewCount == 0)
            Disconnect($"The host ended the stream: {ended.Reason}");
    }

    private void CloseView(StreamView view)
    {
        _keyboard?.Remove(view.Window);

        // A view closing itself is on its own window thread, which Dispose waits for.
        Task.Run(view.Dispose);
    }

    private string Title(string monitorId)
    {
        var monitor = Monitors.FirstOrDefault(m => m.Id == monitorId);
        return $"{HostName}: {monitor?.DisplayName ?? monitorId}";
    }

    /// <summary>The windows open now.</summary>
    public int ViewCount
    {
        get
        {
            lock (_lock)
                return _views.Count;
        }
    }

    /// <summary>Sends a request from a window's menu; if the connection is going away the request is dropped.</summary>
    private async void Send(ControlMessage message)
    {
        try
        {
            await _connection.Control.SendAsync(message, _stop.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or QuicException or IOException or ObjectDisposedException)
        {
        }
    }

    private void ApplyCursor(CursorState state)
    {
        _cursor = state;
        var cursor = _cursors.Get(state.Id);
        foreach (var view in Views)
            view.SetHostCursor(cursor, state.Visible);
    }

    void IStreamViewHost.RequestKeyFrame(byte stream, long droppedFrame) =>
        ((IRecoveryRequester?)_media)?.RequestRecovery(stream, new RecoveryRequest(droppedFrame, -1));

    double IStreamViewHost.MaxMbps => _maxMbps;

    void IStreamViewHost.OnViewClosed(StreamView view)
    {
        var id = view.Started.StreamId;
        bool tracked, last;
        lock (_lock)
        {
            tracked = _views.TryGetValue(id, out var current) && current == view;
            last = tracked && _views.Count == 1;
            if (tracked && !last)
                _views.Remove(id);
        }

        // The last window stays in the list, so ending the session closes it with the rest.
        if (last)
        {
            Disconnect("The last stream window was closed.");
            return;
        }

        if (tracked)
        {
            _media?.RemoveStream(id);
            Send(new CloseStream(id));
        }

        // A window the session no longer tracks is closing already, or was left behind; either way it goes.
        CloseView(view);
    }

    void IStreamViewHost.OnDisconnectRequested() => Disconnect();

    bool IStreamViewHost.IsShownElsewhere(string monitorId, StreamView except)
    {
        lock (_lock)
            return _views.Values.Any(v => v != except && v.Started.MonitorId == monitorId);
    }

    void IStreamViewHost.SwitchDisplay(StreamView view, string monitorId)
    {
        view.ShowNotice($"Switching to {Title(monitorId)}...");
        Send(new OpenStream(monitorId, view.Started.StreamId));
    }

    void IStreamViewHost.AddDisplay(string monitorId) => Send(new OpenStream(monitorId, -1));

    void IStreamViewHost.SetMaxMbps(double mbps)
    {
        _maxMbps = mbps;
        Send(new SetBitrate((uint)(mbps * 1000)));
        foreach (var view in Views)
            view.ShowNotice($"Bitrate ceiling {mbps:F0} Mbps");
    }

    VideoReassembler.Counters? IStreamViewHost.Counters(byte stream) => _media?.Reassembler(stream)?.Total;

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        StreamView[] views;
        lock (_lock)
        {
            views = [.. _views.Values];
            _views.Clear();
        }

        foreach (var view in views)
        {
            _media?.RemoveStream(view.Started.StreamId);
            _keyboard?.Remove(view.Window);
            view.Dispose();
        }

        _keyboard?.Dispose();
        _media?.Dispose();
        await _connection.DisposeAsync().ConfigureAwait(false);
        _cursors.Dispose();
        _adapter?.Dispose();

        _identity.Dispose();
        _stop.Dispose();
    }

    private sealed class FanOutSink(List<IVideoFrameSink> sinks) : IVideoFrameSink
    {
        public void OnFrame(in ReceivedFrame frame, ReadOnlySpan<byte> temporalUnit)
        {
            foreach (var sink in sinks)
                sink.OnFrame(frame, temporalUnit);
        }
    }
}
