using System.Diagnostics;
using System.Net;
using System.Net.Quic;
using System.Security.Cryptography.X509Certificates;
using Quadrant.Client.Views;
using Quadrant.Display;
using Quadrant.Gpu;
using Quadrant.Input;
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

    /// <summary>
    /// Sends this PC's clipboard to the host when a stream window becomes active after it changed, and takes the
    /// host's whenever it changes, if the host shares its clipboard too. Needs <see cref="ShowWindows"/>.
    /// </summary>
    public bool ShareClipboard { get; set; } = true;

    /// <summary>On connecting, asks the host to give its managed displays (dummy plugs) this PC's monitors' modes and arrangement.</summary>
    public bool MatchDisplays { get; set; }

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
/// ends when its last window closes. When the connection drops, or the host stops answering, the windows keep their
/// last picture while the session reconnects to the same host, and each shows its monitor again once it is back.
/// </summary>
public sealed class RemoteSession : IAsyncDisposable, IStreamViewHost
{
    private static readonly TimeSpan HostSilence = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReconnectWindow = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(1);

    // Matching can restart the host's GPU and wait for its displays to come back.
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(60);

    private readonly RemoteSessionOptions _options;
    private readonly Identity _identity;
    private readonly Lock _lock = new();
    private readonly Dictionary<byte, StreamView> _views = [];

    /// <summary>Windows waiting for their monitor while the session reconnects, by monitor id.</summary>
    private readonly Dictionary<string, StreamView> _waiting = [];

    /// <summary>The monitor each running stream shows, which a reconnect asks for again.</summary>
    private readonly Dictionary<byte, string> _active = [];
    private readonly CursorCache _cursors = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SharedClipboard? _clipboard;
    private readonly ClipboardLink _clipboardLink = new();
    private ClientConnection _connection;
    private ClientMediaChannel? _media;
    private KeyboardRouter? _keyboard;
    private GpuAdapter? _adapter;
    private CursorState _cursor = new(0, true);
    private IReadOnlyList<MonitorInfo> _monitors;
    private string? _endReason;

    /// <summary>A notice that came before any window opened.</summary>
    private string? _heldNotice;
    private double _maxMbps;
    private long _lastPong;

    /// <summary>The host shares its clipboard on the current connection.</summary>
    private volatile bool _clipboardShared;

    /// <summary>1 while this PC's clipboard holds something the host has not been sent.</summary>
    private int _clipboardPending = 1;

    private RemoteSession(ClientConnection connection, RemoteSessionOptions options, Identity identity, IReadOnlyList<MonitorInfo> monitors, IReadOnlyList<ScreenMatchInfo> matches)
    {
        _connection = connection;
        _options = options;
        _identity = identity;
        _maxMbps = options.MaxMbps;
        _monitors = monitors;
        Matches = matches;
        Paired = connection.Paired;
        if (options.ShareClipboard && options.ShowWindows)
            _clipboard = OpenClipboard();
    }

    public string HostName => Connection.HostName;

    public string HostFingerprint => Connection.HostFingerprint;

    /// <summary>True when the first connection paired with the host.</summary>
    public bool Paired { get; }

    public IPEndPoint RemoteEndPoint => Connection.RemoteEndPoint;

    /// <summary>What the host did with this PC's monitors when <see cref="RemoteSessionOptions.MatchDisplays"/> asked it; empty otherwise.</summary>
    public IReadOnlyList<ScreenMatchInfo> Matches { get; }

    /// <summary>The host's monitors, as it listed them last.</summary>
    public IReadOnlyList<MonitorInfo> Monitors => Volatile.Read(ref _monitors);

    public ClockSync Clock { get; } = new();

    /// <summary>The media channel, once <see cref="RunAsync"/> has started streaming.</summary>
    public ClientMediaChannel? Media => _media;

    /// <summary>Raised with why the connection dropped when the session starts reconnecting, and with null once it is back; any thread.</summary>
    public event Action<string?>? ConnectionChanged;

    public IReadOnlyList<StreamView> Views
    {
        get
        {
            lock (_lock)
                return [.. _views.Values, .. _waiting.Values];
        }
    }

    private ClientConnection Connection => Volatile.Read(ref _connection);

    /// <summary>The hosts this client has paired with.</summary>
    public static TrustStore PairedHosts(RemoteSessionOptions options) => new FileTrustStore(Path.Combine(options.DataDirectory, "hosts.txt"));

    /// <summary>
    /// Connects and authenticates. A host this client has not paired with shows a PIN, and <paramref name="askPin"/>
    /// asks the user for it; without it, such a host throws <see cref="PairingRequiredException"/>.
    /// </summary>
    /// <param name="expectedFingerprint">The paired host the user chose, if any; another host at the address is refused.</param>
    public static async Task<RemoteSession> ConnectAsync(
        string host, RemoteSessionOptions options, PinPrompt? askPin, string? expectedFingerprint = null, CancellationToken cancellationToken = default)
    {
        var identity = Identity.LoadOrCreate(
            Path.Combine(SecureDirectory.Prepare(options.DataDirectory), "identity.txt"), options.ClientName, StoreLocation.CurrentUser, IdentityRole.Client);
        try
        {
            var (connection, monitors) = await OpenAsync(host, identity, options, askPin, expectedFingerprint, cancellationToken).ConfigureAwait(false);
            IReadOnlyList<ScreenMatchInfo> matches = [];
            try
            {
                if (options.MatchDisplays)
                    (monitors, matches) = await MatchAsync(connection, monitors, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            return new RemoteSession(connection, options, identity, monitors, matches);
        }
        catch
        {
            identity.Dispose();
            throw;
        }
    }

    /// <summary>Connects and authenticates, then waits for the host's monitors, which it sends first.</summary>
    private static async Task<(ClientConnection Connection, IReadOnlyList<MonitorInfo> Monitors)> OpenAsync(
        string host, Identity identity, RemoteSessionOptions options, PinPrompt? askPin, string? expectedFingerprint, CancellationToken cancellationToken)
    {
        var connection = await HostConnector.ConnectAsync(host, identity, PairedHosts(options), options.ClientName, askPin, expectedFingerprint, cancellationToken).ConfigureAwait(false);
        try
        {
            var list = await connection.Control.ReceiveAsync<MonitorList>(cancellationToken).ConfigureAwait(false);
            return (connection, list.Monitors);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Sends this PC's monitors as its desktop shows them, and waits while the host gives its managed displays their
    /// modes. Only on the first connection: a reconnect finds the host's displays as matched.
    /// </summary>
    private static async Task<(IReadOnlyList<MonitorInfo> Monitors, IReadOnlyList<ScreenMatchInfo> Matches)> MatchAsync(
        ClientConnection connection, IReadOnlyList<MonitorInfo> monitors, CancellationToken cancellationToken)
    {
        var displays = DisplayTargets.Enumerate(activeOnly: true)
            .Select(t => new ClientDisplay(t.MonitorName, (uint)t.Width, (uint)t.Height, t.RefreshMilliHertz, t.Left, t.Top, t.IsPrimary))
            .ToList();
        if (displays.Count == 0)
            return (monitors, []);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(MatchTimeout);
        await connection.Control.SendAsync(new MatchDisplays(displays), timeout.Token).ConfigureAwait(false);
        while (true)
        {
            switch (await connection.Control.ReceiveAsync(timeout.Token).ConfigureAwait(false))
            {
                case MonitorList list:
                    monitors = list.Monitors;
                    break;
                case DisplaysMatched matched:
                    return (monitors, [.. matched.Matches.Where(m => m.ClientIndex < displays.Count).Select(m =>
                        new ScreenMatchInfo(displays[m.ClientIndex], m.MonitorId.Length > 0 ? m.MonitorId : null, m.Reason.Length > 0 ? m.Reason : null))]);
                case ErrorMessage error:
                    throw new ControlProtocolException(error.Message);
            }
        }
    }

    /// <summary>
    /// Streams the given monitors until the host ends the session, a window closes, the connection drops and does
    /// not come back, or <paramref name="cancellationToken"/> fires. Returns why the session ended.
    /// </summary>
    public async Task<string> RunAsync(IReadOnlyList<string> monitorIds, IStreamObserver? observer = null, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        var token = linked.Token;
        try
        {
            while (true)
            {
                var (reason, reconnect) = await StreamAsync(monitorIds, observer, token).ConfigureAwait(false);
                if (!reconnect)
                    return reason;

                HoldViews(reason);
                if (await ReconnectAsync(reason, token).ConfigureAwait(false) is { } failure)
                    return failure;

                monitorIds = AvailableMonitors();
                if (monitorIds.Count == 0)
                    return "The host no longer has the monitors this session showed.";
            }
        }
        catch (OperationCanceledException)
        {
            return _endReason ?? "Disconnected.";
        }
    }

    /// <summary>
    /// Streams over the current connection until it ends. Returns why, and whether reconnecting may bring it back: not
    /// when the host said why it ended the session, or when the user did.
    /// </summary>
    private async Task<(string Reason, bool Reconnect)> StreamAsync(IReadOnlyList<string> monitorIds, IStreamObserver? observer, CancellationToken token)
    {
        using var connectionStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var stop = connectionStop.Token;
        var connection = Connection;
        var control = connection.Control;
        Task? pinger = null, watchdog = null, clipboard = null;
        try
        {
            await control.SendAsync(
                new StartStreams(monitorIds, (uint)(_options.MaxMbps * 1000), _options.FecPercent, _options.MaxDatagram, _clipboard is not null), stop).ConfigureAwait(false);
            var started = await AwaitSessionStartedAsync(control, list => Volatile.Write(ref _monitors, list.Monitors), ShowNotice, stop).ConfigureAwait(false);
            StartMedia(started);
            if (started.ShareClipboard && _clipboard is not null)
            {
                _clipboardShared = true;
                clipboard = _clipboardLink.ReceiveAsync(connection, TakeClipboardAsync, stop);
                if (Views.Any(v => v.Window.IsActive))
                    SendClipboard();
            }

            Volatile.Write(ref _lastPong, 0);
            pinger = ClockSync.PingAsync(control, stop);
            watchdog = WatchHostAsync(connectionStop);
            while (true)
            {
                var message = await control.ReceiveAsync(stop).ConfigureAwait(false);
                switch (message)
                {
                    case StreamStarted stream:
                        OpenStream(stream, observer);
                        break;
                    case StreamEnded ended:
                        EndStream(ended);
                        observer?.OnStreamEnded(ended.StreamId, ended.Reason);
                        break;
                    case MonitorList list:
                        Volatile.Write(ref _monitors, list.Monitors);
                        break;
                    case Notice notice:
                        ShowNotice(notice.Message);
                        break;
                    case Pong pong:
                        Volatile.Write(ref _lastPong, Stopwatch.GetTimestamp());
                        Clock.OnPong(pong.ClientMicros, pong.HostMicros, WireClock.Now);
                        break;
                    case CursorShape shape:
                        _cursors.Add(shape);
                        break;
                    case CursorState state:
                        ApplyCursor(state);
                        break;
                    case ErrorMessage error:
                        return ($"The host ended the session: {error.Message}", false);
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return ("The host stopped answering.", true);
        }
        catch (Exception e) when (e is QuicException or EndOfStreamException or IOException)
        {
            return ($"The connection closed: {e.Message}", true);
        }
        finally
        {
            _clipboardShared = false;
            await connectionStop.CancelAsync().ConfigureAwait(false);
            if (pinger is not null)
                await pinger.ConfigureAwait(false);

            if (watchdog is not null)
                await watchdog.ConfigureAwait(false);

            if (clipboard is not null)
                await clipboard.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>
    /// Waits for the host's <see cref="SessionStarted"/>. A host that arranges its screens for the session lists its
    /// monitors again first, or sends a <see cref="Notice"/> when it could not arrange them.
    /// </summary>
    internal static async Task<SessionStarted> AwaitSessionStartedAsync(
        ControlChannel control, Action<MonitorList> listed, Action<string> noticed, CancellationToken cancellationToken)
    {
        while (true)
        {
            switch (await control.ReceiveAsync(cancellationToken).ConfigureAwait(false))
            {
                case SessionStarted started:
                    return started;
                case MonitorList list:
                    listed(list);
                    break;
                case Notice notice:
                    noticed(notice.Message);
                    break;
                case ErrorMessage error:
                    throw new ControlProtocolException(error.Message);
                case var other:
                    throw new ControlProtocolException($"Expected SessionStarted but received {other.Type}.");
            }
        }
    }

    /// <summary>Shows a notice in every window, or in the first to open when there is none yet.</summary>
    private void ShowNotice(string message)
    {
        var views = Views;
        if (views.Count == 0)
        {
            Volatile.Write(ref _heldNotice, message);
            return;
        }

        foreach (var view in views)
            view.ShowNotice(message);
    }

    /// <summary>
    /// Ends the connection when the host has not answered a ping for a while; QUIC alone notices a vanished host only
    /// after its idle timeout. Starts counting once the host has answered once, since it answers only after its
    /// streams have started.
    /// </summary>
    private async Task WatchHostAsync(CancellationTokenSource connectionStop)
    {
        try
        {
            while (true)
            {
                await Task.Delay(1000, connectionStop.Token).ConfigureAwait(false);
                var last = Volatile.Read(ref _lastPong);
                if (last != 0 && Stopwatch.GetElapsedTime(last) > HostSilence)
                {
                    await connectionStop.CancelAsync().ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Starts the media channel on the first connection, and points it at the new session after a reconnect.</summary>
    private void StartMedia(SessionStarted started)
    {
        if (_media is not null)
        {
            _media.Retarget(RemoteEndPoint.Address, started.MediaPort, started.HostToClientKey, started.ClientToHostKey);
            return;
        }

        _media = new ClientMediaChannel(RemoteEndPoint.Address, started.MediaPort, started.HostToClientKey, started.ClientToHostKey) { DropRate = _options.DropRate };
        _media.Start();
        if (_options.ShowWindows)
        {
            _adapter = GpuAdapter.FirstHardware();
            _keyboard = new KeyboardRouter(_media.Input);
        }
    }

    /// <summary>Keeps every window, with its last picture, waiting for its monitor while the session reconnects.</summary>
    private void HoldViews(string reason)
    {
        StreamView[] held;
        lock (_lock)
        {
            foreach (var (id, view) in _views)
            {
                _media?.RemoveStream(id);
                _waiting[view.Started.MonitorId] = view;
            }

            _views.Clear();
            held = [.. _waiting.Values];
        }

        // The new connection numbers its cursors from the start again.
        _cursors.Reset();
        foreach (var view in held)
        {
            view.SetHostCursor(0, true);
            view.ShowNotice($"{reason} Reconnecting...", ReconnectWindow);
        }
    }

    /// <summary>Connects to the same host again, without pairing. Returns null once connected, else why it gave up.</summary>
    private async Task<string?> ReconnectAsync(string reason, CancellationToken token)
    {
        ConnectionChanged?.Invoke(reason);
        var address = RemoteEndPoint.ToString();
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                attempt.CancelAfter(AttemptTimeout);
                var (connection, monitors) = await OpenAsync(address, _identity, _options, askPin: null, HostFingerprint, attempt.Token).ConfigureAwait(false);
                Volatile.Write(ref _monitors, monitors);
                var old = Interlocked.Exchange(ref _connection, connection);
                await old.DisposeAsync().ConfigureAwait(false);
                ConnectionChanged?.Invoke(null);
                return null;
            }
            catch (PairingRequiredException)
            {
                return $"{reason} The host no longer knows this PC; pair with it again.";
            }
            catch (HostMismatchException)
            {
                return $"{reason} Another host now answers at {address}.";
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                if (Stopwatch.GetElapsedTime(started) > ReconnectWindow)
                    return $"{reason} Could not reconnect: {(e is OperationCanceledException ? "the host did not answer." : e.Message)}";
            }

            await Task.Delay(RetryInterval, token).ConfigureAwait(false);
        }
    }

    /// <summary>The monitors to stream again after a reconnect; windows whose monitor the host no longer lists close.</summary>
    private List<string> AvailableMonitors()
    {
        var monitors = Monitors;
        var ids = new List<string>();
        var gone = new List<StreamView>();
        lock (_lock)
        {
            foreach (var monitorId in _active.Values)
            {
                if (monitors.Any(m => m.Id == monitorId))
                    ids.Add(monitorId);
                else if (_waiting.Remove(monitorId, out var view))
                    gone.Add(view);
            }

            _active.Clear();
        }

        foreach (var view in gone)
            CloseView(view);

        return ids;
    }

    /// <summary>Ends <see cref="RunAsync"/>; any thread.</summary>
    public void Disconnect(string reason = "Disconnected.")
    {
        _endReason ??= reason;
        _stop.Cancel();
    }

    /// <summary>
    /// Opens a window for a new stream, or shows it in the window of the stream it replaces, or in the window that
    /// waited for its monitor across a reconnect.
    /// </summary>
    private void OpenStream(StreamStarted started, IStreamObserver? observer)
    {
        var sinks = new List<IVideoFrameSink>(2);
        if (observer?.OnStreamStarted(started) is { } observed)
            sinks.Add(observed);

        lock (_lock)
        {
            if (started.ReplacesStream >= 0)
                _active.Remove((byte)started.ReplacesStream);

            _active[started.StreamId] = started.MonitorId;
        }

        if (_options.ShowWindows)
        {
            var title = Title(started.MonitorId);
            StreamView? view = null;
            lock (_lock)
            {
                if ((started.ReplacesStream >= 0 && _views.Remove((byte)started.ReplacesStream, out view)) || _waiting.Remove(started.MonitorId, out view))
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
                if (Interlocked.Exchange(ref _heldNotice, null) is { } held)
                    view.ShowNotice(held);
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
            {
                _views.TryGetValue(ended.StreamId, out view);
            }
            else
            {
                _active.Remove(ended.StreamId);
                _views.Remove(ended.StreamId, out view);
            }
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
                return _views.Count + _waiting.Count;
        }
    }

    /// <summary>Sends a request from a window's menu; if the connection is going away the request is dropped.</summary>
    private async void Send(ControlMessage message)
    {
        try
        {
            await Connection.Control.SendAsync(message, _stop.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or QuicException or IOException or ObjectDisposedException)
        {
        }
    }

    private SharedClipboard? OpenClipboard()
    {
        try
        {
            var clipboard = new SharedClipboard();
            clipboard.Changed += OnClipboardChanged;
            return clipboard;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /// <summary>Another program changed this PC's clipboard; on the clipboard's thread.</summary>
    private void OnClipboardChanged()
    {
        Volatile.Write(ref _clipboardPending, 1);
        if (Views.Any(v => v.Window.IsActive))
            SendClipboard();
    }

    /// <summary>Sends this PC's clipboard if the host has not been sent it yet.</summary>
    private async void SendClipboard()
    {
        if (!_clipboardShared || _clipboard is not { } clipboard || Interlocked.Exchange(ref _clipboardPending, 0) == 0)
            return;

        try
        {
            // A clipboard the connection dropped goes again once it is back.
            if (await clipboard.ReadAsync().ConfigureAwait(false) is { } content
                && !await _clipboardLink.SendAsync(Connection, content, _stop.Token).ConfigureAwait(false)
                && !_clipboardShared)
                Volatile.Write(ref _clipboardPending, 1);
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
        {
        }
        catch (Exception e)
        {
            foreach (var view in Views)
                view.ShowNotice($"This PC's clipboard could not be sent: {e.Message}");
        }
    }

    private async Task TakeClipboardAsync(ClipboardContent content)
    {
        try
        {
            await _clipboard!.WriteAsync(content).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception)
        {
            foreach (var view in Views)
                view.ShowNotice($"The host's clipboard could not be copied here: {e.Message}");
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
            var waiting = !tracked && _waiting.TryGetValue(view.Started.MonitorId, out var held) && held == view;
            last = (tracked || waiting) && _views.Count + _waiting.Count == 1;
            if (!last && (tracked || waiting))
            {
                if (tracked)
                    _views.Remove(id);
                else
                    _waiting.Remove(view.Started.MonitorId);

                _active.Remove(id);
            }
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

    void IStreamViewHost.SendSecureAttention() => Send(new SecureAttention());

    void IStreamViewHost.OnViewActivated() => SendClipboard();

    VideoReassembler.Counters? IStreamViewHost.Counters(byte stream) => _media?.Reassembler(stream)?.Total;

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        StreamView[] views;
        lock (_lock)
        {
            views = [.. _views.Values, .. _waiting.Values];
            _views.Clear();
            _waiting.Clear();
        }

        foreach (var view in views)
        {
            _media?.RemoveStream(view.Started.StreamId);
            _keyboard?.Remove(view.Window);
            view.Dispose();
        }

        _keyboard?.Dispose();
        _media?.Dispose();
        _clipboard?.Dispose();

        // Tells the host the session is over, so it puts its screens back now rather than waiting for a reconnect.
        await Connection.Control.SendErrorAsync(_endReason ?? "Disconnected.").ConfigureAwait(false);
        await Connection.DisposeAsync().ConfigureAwait(false);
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

/// <summary>Which host monitor mirrors one of this PC's monitors, or why none does.</summary>
public sealed record ScreenMatchInfo(ClientDisplay Display, string? MonitorId, string? Reason);
