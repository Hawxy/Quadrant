using System.Diagnostics;
using System.Net;
using System.Net.Quic;
using System.Threading.Channels;
using Quadrant.Input;
using Quadrant.Protocol;
using Quadrant.Transport.Congestion;
using Quadrant.Transport.Control;
using Quadrant.Transport.Hosting;
using Quadrant.Transport.Media;

namespace Quadrant.Host.Agent;

/// <summary>
/// One connected client: offers the monitors, streams the ones it asks for over the session's media channel (opening,
/// switching and closing streams as the client asks), steers each stream from the client's feedback (bitrate, FEC,
/// recovery), replays the client's keyboard and mouse, and tells the client which cursor to show, until the client
/// leaves or the agent stops. A stream whose monitor changes mode, moves to another output, or whose GPU device is
/// lost is replaced by a new one on the same monitor, so the client's window stays. Before streaming, the client may
/// have the host's managed displays take its monitors' modes, and the streamed monitors become the host's desktop
/// (<see cref="SessionScreens"/>).
/// </summary>
/// <param name="takenOver">Cancelled when the same client connects again, which ends this session in favour of the new one.</param>
internal sealed class ClientSession(
    HostConnection connection, MonitorCatalog catalog, MediaSocket media, ServeOptions options, AgentLifetime lifetime, SessionScreens screens, CancellationToken takenOver)
    : IHostMediaEvents, IInputLayout
{
    private const int CursorIntervalMilliseconds = 16;

    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MediaTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ClientSilence = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AcknowledgeTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan UnavailableNotice = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DeviceRecoveryTimeout = TimeSpan.FromSeconds(30);

    private readonly SessionStream?[] _streams = new SessionStream?[256];

    /// <summary>Serializes opening and ending streams between the control and supervise loops.</summary>
    private readonly SemaphoreSlim _streamsLock = new(1, 1);
    private readonly Channel<ControlMessage> _requests = Channel.CreateUnbounded<ControlMessage>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private IReadOnlyList<AgentMonitor> _monitors = [];
    private HostMediaChannel? _channel;
    private InputInjector? _input;
    private SharedClipboard? _clipboard;
    private BitrateController? _controller;
    private int _maxDatagram;
    private int _nextStreamId;
    private bool _unavailableNoticed;

    private string Who => $"{connection.ClientName} ({connection.RemoteEndPoint})";

    /// <summary>The client ended the session itself, rather than dropping or being turned away.</summary>
    public bool ClientLeft { get; private set; }

    public async Task RunAsync()
    {
        var control = connection.Control;
        using var session = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, takenOver);
        try
        {
            await OfferAsync(session.Token);
            var (start, matched) = await AwaitStartAsync(session.Token);
            var selected = new List<AgentMonitor>();
            foreach (var id in start.MonitorIds)
            {
                if (_monitors.FirstOrDefault(m => m.Id == id) is not { } monitor)
                    throw new ControlProtocolException($"The host has no monitor {id}.");

                selected.Add(monitor);
            }

            if (selected.Count == 0)
                throw new ControlProtocolException("Choose at least one monitor to stream.");

            selected = await ShowSelectedAsync(selected, matched, session.Token);

            var maxBps = (long)(options.MaxMbps * 1_000_000);
            if (start.MaxBitrateKbps > 0)
                maxBps = Math.Min(maxBps, start.MaxBitrateKbps * 1000L);

            _controller = new BitrateController(maxBps, (long)(options.MinMbps * 1_000_000), start.FecPercent);
            _maxDatagram = Math.Clamp((int)start.MaxDatagram, 576, 1472);

            var hostToClient = PacketCipher.NewKey();
            var clientToHost = PacketCipher.NewKey();
            _input = options.Input switch
            {
                InputMode.On => new InputInjector(this),
                InputMode.Log => InputInjector.Logging(this, Console.Out),
                _ => null,
            };
            if (start.ShareClipboard && options.Clipboard)
                _clipboard = OpenClipboard();

            _channel = new HostMediaChannel(media, hostToClient, clientToHost, this);
            _channel.Start();
            await control.SendAsync(new SessionStarted((ushort)media.Port, hostToClient, clientToHost, _clipboard is not null), session.Token);
            if (!await Within(_channel.ClientKnown, MediaTimeout, session.Token))
                throw new ControlProtocolException($"No media datagrams arrived from the client within {MediaTimeout.TotalSeconds:F0} s; check that the host's firewall allows UDP port {media.Port}.");

            Console.WriteLine($"Session with {Who}: {selected.Count} stream(s), up to {maxBps / 1e6:F0} Mbps, FEC {start.FecPercent}%, datagrams of {_maxDatagram} bytes.");
            var streams = new List<SessionStream>(selected.Count);
            foreach (var monitor in selected)
            {
                SessionStream stream;
                try
                {
                    stream = CreateStream(monitor, leaving: null);
                }
                catch (NotSupportedException e)
                {
                    throw new ControlProtocolException($"The host cannot stream monitor {monitor.Id}: {e.Message}");
                }

                await AnnounceAsync(stream, replaces: -1, session.Token);
                streams.Add(stream);
            }

            foreach (var stream in streams)
                await StartWhenAcknowledgedAsync(stream, session.Token);

            List<Task> loops = [ControlLoopAsync(session.Token), RequestLoopAsync(session.Token), SuperviseAsync(session.Token), CursorLoopAsync(session.Token)];
            if (_clipboard is not null)
                loops.Add(ShareClipboardAsync(_clipboard, session.Token));

            var ended = await Task.WhenAny(loops);
            await session.CancelAsync();

            // Every loop must finish before the streams are torn down; the first to end says why.
            await Task.WhenAll(loops).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await ended;
        }
        catch (Exception e) when (e is ControlProtocolException or InvalidDataException)
        {
            Console.WriteLine($"Session with {Who} failed: {e.Message}");
            await control.SendErrorAsync(e.Message);
        }
        catch (Exception e) when (e is SessionEndedException or OperationCanceledException or QuicException or EndOfStreamException or IOException)
        {
            ClientLeft = e is SessionEndedException { ClientLeft: true };
            if (takenOver.IsCancellationRequested)
            {
                Console.WriteLine($"Session with {Who} handed over to the client's new connection.");
            }
            else if (lifetime.StoppedByService)
            {
                // The service moves the agent to the new console session, so the client reconnects instead of giving up.
                Console.WriteLine($"Ending the session with {Who}: the service is restarting the agent.");
            }
            else if (lifetime.IsStopping)
            {
                Console.WriteLine($"Ending the session with {Who}: the agent is stopping.");
                await control.SendErrorAsync("The host is shutting down.");
            }
            else
            {
                Console.WriteLine($"Session with {Who} ended: {Describe(e)}");
            }
        }
        finally
        {
            for (var i = 0; i < _streams.Length; i++)
            {
                if (_streams[i] is { } stream)
                    EndStream(stream, "Total");
            }

            _channel?.Dispose();
            _clipboard?.Dispose();
            _input?.ReleaseAll();
            _input?.Dispose();
            _streamsLock.Dispose();
        }
    }

    /// <summary>
    /// Waits for the client's <see cref="StartStreams"/>. A <see cref="MatchDisplays"/> before it, once per session,
    /// gives the host's managed displays the client's modes first, then lists the monitors again.
    /// </summary>
    private async Task<(StartStreams Start, MatchOutcome? Matched)> AwaitStartAsync(CancellationToken cancellationToken)
    {
        MatchOutcome? matched = null;
        while (true)
        {
            using var startTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            startTimeout.CancelAfter(StartTimeout);
            switch (await connection.Control.ReceiveAsync(startTimeout.Token))
            {
                case StartStreams start:
                    return (start, matched);
                case MatchDisplays match when matched is null:
                    Console.WriteLine($"Session with {Who}: matching {match.Displays.Count} client monitor(s).");
                    matched = await DisplayMatching.MatchAsync(match.Displays, connection.ClientFingerprint, Path.Combine(options.DataDirectory, "display-pairings.json"), cancellationToken);

                    // A GPU restart loses every device the catalog made.
                    if (matched.Restarted)
                        catalog.Reset();

                    var listed = await OfferAsync(cancellationToken);
                    await connection.Control.SendAsync(new DisplaysMatched([.. matched.Matches.Select(m => new DisplayMatch(
                        m.ClientIndex, m.SourceName is { } name ? listed.Find(a => a.Output.Name == name)?.Id ?? "" : "", m.Reason ?? ""))]), cancellationToken);
                    break;
                case ErrorMessage error:
                    throw new SessionEndedException(error.Message, clientLeft: true);
                case var other:
                    throw new ControlProtocolException($"Expected StartStreams but received {other.Type}.");
            }
        }
    }

    /// <summary>
    /// Makes the selected monitors the host's whole desktop, as the host's preferences ask, arranged as the client's
    /// monitors are when they were matched. Returns the selected monitors as they are attached afterwards.
    /// </summary>
    private async Task<List<AgentMonitor>> ShowSelectedAsync(List<AgentMonitor> selected, MatchOutcome? matched, CancellationToken cancellationToken)
    {
        var turnOff = LocalHost.ReadPreferences(options.DataDirectory).TurnOffOtherScreens;
        if (!turnOff && matched is not { Positions.Count: > 0 })
            return selected;

        var names = selected.Select(m => m.Output.Name).ToList();
        var primary = matched?.Primary is { } p && names.Contains(p, StringComparer.OrdinalIgnoreCase) ? p : names[0];
        if (screens.Show(connection.ClientFingerprint, names, primary, matched?.Positions, turnOff) is { } problem)
        {
            Console.WriteLine($"Session with {Who}: {problem}");
            await connection.Control.SendAsync(new Notice(problem), cancellationToken);
            return selected;
        }

        var now = await OfferAsync(cancellationToken);
        return [.. selected.Select(m => now.Find(m.IsSame) ?? throw new ControlProtocolException($"{m.Label} went away while the host's screens were arranged."))];
    }

    /// <summary>Lists the monitors and offers them to the client; requests name monitors from this list.</summary>
    private async Task<List<AgentMonitor>> OfferAsync(CancellationToken cancellationToken)
    {
        var monitors = catalog.Monitors();
        _monitors = monitors;
        await connection.Control.SendAsync(Offer(monitors), cancellationToken);
        return monitors;
    }

    private static MonitorList Offer(IReadOnlyList<AgentMonitor> monitors)
    {
        var offered = new List<MonitorInfo>(monitors.Count);
        foreach (var m in monitors)
            offered.Add(new MonitorInfo(m.Id, m.Output.Name, (uint)m.Output.Width, (uint)m.Output.Height, m.Output.RefreshRate * 1000, m.Output.IsPrimary));

        return new MonitorList(offered);
    }

    private static async Task<bool> Within(Task task, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            await task.WaitAsync(timeout, cancellationToken);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// Creates and registers a stream's pipeline; <see cref="AnnounceAsync"/> tells the client, and the pipeline starts
    /// in <see cref="StartWhenAcknowledgedAsync"/>.
    /// </summary>
    /// <param name="leaving">A stream this one will replace, which no longer counts towards the bitrate split.</param>
    private SessionStream CreateStream(AgentMonitor monitor, SessionStream? leaving)
    {
        var id = NextStreamId();
        var pixelRate = PixelRate(monitor, monitor.Output.RefreshRate);
        var settings = options.Encoder.Settings(BitrateController.Share(_controller!.TargetBps, pixelRate, TotalPixelRate() - (leaving?.PixelRate ?? 0) + pixelRate));

        // A key frame can fill the VBV at the session's full rate.
        var largestFrame = _controller.TargetBps / 8.0 / Math.Max(monitor.Output.RefreshRate, 30) * settings.VbvFrames;
        var packetizer = _channel!.CreateStream(id, _maxDatagram, _controller.FecPercent, (int)Math.Clamp(largestFrame, 256 * 1024, 8 * 1024 * 1024));
        var metrics = new StreamMonitor();
        StreamPipeline pipeline;
        try
        {
            pipeline = new StreamPipeline(monitor.Adapter, catalog.Device(monitor), monitor.Output.Index, settings, new NetworkSink(packetizer, metrics));
        }
        catch
        {
            _channel.RemoveStream(id);
            packetizer.Dispose();
            metrics.Dispose();
            throw;
        }

        var stream = new SessionStream(id, monitor, pipeline, metrics, packetizer, PixelRate(monitor, pipeline.FrameRate));
        Volatile.Write(ref _streams[id], stream);
        ApplyBitrate();
        return stream;
    }

    private async Task AnnounceAsync(SessionStream stream, short replaces, CancellationToken cancellationToken)
    {
        var pipeline = stream.Pipeline;
        var share = BitrateController.Share(_controller!.TargetBps, stream.PixelRate, TotalPixelRate());
        await connection.Control.SendAsync(
            new StreamStarted(stream.Id, stream.Monitor.Id, pipeline.Width, pipeline.Height, pipeline.FrameRate, (uint)(pipeline.RefreshRate * 1000), (uint)(share / 1000), replaces),
            cancellationToken);
        Console.WriteLine($"[{stream.Label}] {pipeline.Width}x{pipeline.Height} at {pipeline.RefreshRate:F2} Hz, {share / 1e6:F1} Mbps at {pipeline.FrameRate} fps");
    }

    /// <summary>Ids go round, so an id comes back only after the other 255, long after any late datagram of its last stream.</summary>
    private byte NextStreamId()
    {
        for (var i = 0; i < _streams.Length; i++)
        {
            var id = (byte)(_nextStreamId++ & 0xFF);
            if (Volatile.Read(ref _streams[id]) is null)
                return id;
        }

        throw new ControlProtocolException("The session has 256 streams open.");
    }

    /// <summary>The client lists a stream in its feedback once it can receive it; starting earlier would lose the key frame.</summary>
    private static async Task StartWhenAcknowledgedAsync(SessionStream stream, CancellationToken cancellationToken)
    {
        await Within(stream.Acknowledged, AcknowledgeTimeout, cancellationToken);
        stream.Pipeline.Start();
    }

    private void EndStream(SessionStream stream, string reason)
    {
        Volatile.Write(ref _streams[stream.Id], null);
        _channel!.RemoveStream(stream.Id);
        stream.Pipeline.Stop();
        Console.WriteLine($"[{stream.Label}] {reason}: {StatusLine.Total(stream.Metrics)}, {stream.Recoveries} recoveries");
        stream.Pipeline.Dispose();
        stream.Metrics.Dispose();
        stream.Packetizer.Dispose();
        ApplyBitrate();
    }

    /// <summary>Answers the client at once; requests that open or close streams wait their turn in <see cref="RequestLoopAsync"/>, so pings get answers while a stream starts.</summary>
    private async Task ControlLoopAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var message = await connection.Control.ReceiveAsync(cancellationToken);
            switch (message)
            {
                case Ping ping:
                    await connection.Control.SendAsync(new Pong(ping.ClientMicros, WireClock.Now), cancellationToken);
                    break;
                case OpenStream or CloseStream:
                    _requests.Writer.TryWrite(message);
                    break;
                case SetBitrate bitrate:
                    var maxBps = Math.Min((long)(options.MaxMbps * 1_000_000), bitrate.MaxBitrateKbps * 1000L);
                    _controller!.SetMaximum(maxBps);
                    Console.WriteLine($"Session with {Who}: the client set the ceiling to {maxBps / 1e6:F0} Mbps.");
                    break;
                case SecureAttention:
                    await connection.Control.SendAsync(new Notice(PressCtrlAltDel()), cancellationToken);
                    break;
                case ErrorMessage error:
                    throw new SessionEndedException(error.Message, clientLeft: true);
            }
        }
    }

    private async Task RequestLoopAsync(CancellationToken cancellationToken)
    {
        await foreach (var request in _requests.Reader.ReadAllAsync(cancellationToken))
        {
            if (request is OpenStream open)
                await OpenStreamAsync(open, cancellationToken);
            else if (request is CloseStream close)
                await CloseStreamAsync(close.StreamId, cancellationToken);
        }
    }

    /// <summary>Has the service press Ctrl+Alt+Del, and says what happened.</summary>
    private string PressCtrlAltDel()
    {
        if (lifetime.SecureAttention is not { } sas)
            return "Ctrl+Alt+Del needs the host to run as the Quadrant service.";

        if (!Interop.SecureAttention.ServicesAllowed)
            return "The host's policy does not let services press Ctrl+Alt+Del (Disable or enable software Secure Attention Sequence).";

        Console.WriteLine($"Session with {Who}: Ctrl+Alt+Del.");
        sas.Set();
        return "Sent Ctrl+Alt+Del.";
    }

    /// <summary>Adds a stream, or switches one to another monitor; a switch keeps the old stream if the new one fails.</summary>
    private async Task OpenStreamAsync(OpenStream open, CancellationToken cancellationToken)
    {
        await _streamsLock.WaitAsync(cancellationToken);
        try
        {
            var replaced = open.ReplacesStream is >= 0 and <= byte.MaxValue ? Volatile.Read(ref _streams[open.ReplacesStream]) : null;
            if (_monitors.FirstOrDefault(m => m.Id == open.MonitorId) is not { } offered)
            {
                await connection.Control.SendAsync(new Notice($"The host has no monitor {open.MonitorId}."), cancellationToken);
                return;
            }

            if (Streaming(offered.Id) is { } existing && existing != replaced)
            {
                await connection.Control.SendAsync(new Notice($"{offered.Label} is already streaming."), cancellationToken);
                return;
            }

            var stream = await TryCreateStreamAsync(
                offered, replaced, $"Session with {Who}: could not open {offered.Label}", error => new Notice($"Could not stream {offered.Label}: {error}"), cancellationToken);
            if (stream is null)
                return;

            if (replaced is not null)
            {
                EndStream(replaced, $"Switched to {offered.Label}");
                await connection.Control.SendAsync(new StreamEnded(replaced.Id, $"Switched to {offered.Label}.", Replaced: true), cancellationToken);
            }

            await AnnounceAsync(stream, (short)(replaced?.Id ?? -1), cancellationToken);
            await StartWhenAcknowledgedAsync(stream, cancellationToken);
        }
        finally
        {
            _streamsLock.Release();
        }
    }

    private async Task CloseStreamAsync(byte id, CancellationToken cancellationToken)
    {
        await _streamsLock.WaitAsync(cancellationToken);
        try
        {
            if (Volatile.Read(ref _streams[id]) is not { } stream)
                return;

            EndStream(stream, "Closed by the client");
            await connection.Control.SendAsync(new StreamEnded(id, "Closed by the client."), cancellationToken);
        }
        finally
        {
            _streamsLock.Release();
        }
    }

    private SessionStream? Streaming(string monitorId)
    {
        for (var i = 0; i < _streams.Length; i++)
        {
            if (Volatile.Read(ref _streams[i]) is { } stream && stream.Monitor.Id == monitorId)
                return stream;
        }

        return null;
    }

    /// <summary>
    /// Each second: prints a line per stream, replaces streams that stopped, tells the client when the screen cannot be
    /// captured, and watches for a silent client. Every other second it also follows changes to the monitors.
    /// </summary>
    private async Task SuperviseAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var ticks = 0;
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            ticks++;
            if (Stopwatch.GetElapsedTime(_channel!.LastClientPacket) > ClientSilence)
                throw new SessionEndedException($"nothing arrived from the client for {ClientSilence.TotalSeconds:F0} s.");

            await _streamsLock.WaitAsync(cancellationToken);
            try
            {
                if (ticks == options.RemoveDeviceAfter)
                {
                    Console.WriteLine("Removing the GPU devices, as --remove-device-after asks.");
                    catalog.RemoveDevices();
                }

                for (var i = 0; i < _streams.Length; i++)
                {
                    if (Volatile.Read(ref _streams[i]) is not { } stream)
                        continue;

                    var pipeline = stream.Pipeline;
                    if (pipeline.State is StreamState.Stopped or StreamState.Faulted)
                    {
                        if (pipeline.DeviceLost)
                        {
                            await RecoverDeviceAsync(cancellationToken);
                            break;
                        }

                        await EndStoppedStreamAsync(stream, cancellationToken);
                        continue;
                    }

                    Console.WriteLine($"[{stream.Label}] {StatusLine.Format(pipeline, stream.Metrics.Latest, stream.Allocations)}  | {stream.TakeNetworkLine(_controller!)}");
                }

                if (ticks % 2 == 0)
                    await CheckMonitorsAsync(cancellationToken);

                await NoticeUnavailableAsync(cancellationToken);
            }
            finally
            {
                _streamsLock.Release();
            }
        }
    }

    /// <summary>
    /// Ends a stream whose pipeline stopped. After a mode change, or when its output went away but a monitor of the same
    /// name is attached (possibly as another output), a new stream takes its place.
    /// </summary>
    private async Task EndStoppedStreamAsync(SessionStream stream, CancellationToken cancellationToken)
    {
        var pipeline = stream.Pipeline;
        var reason = pipeline.StopReason ?? "Stopped";
        var monitor = pipeline.ModeChanged || pipeline.OutputLost ? FindMonitor(stream.Monitor) : null;
        if (monitor is null && pipeline.OutputLost)
            reason = $"{stream.Monitor.Output.Name} was disconnected.";

        EndStream(stream, monitor is not null ? "Restarting; until then" : reason);
        await connection.Control.SendAsync(new StreamEnded(stream.Id, reason, Replaced: monitor is not null), cancellationToken);
        if (monitor is not null)
            await ReplaceAsync(stream, monitor, cancellationToken);
    }

    /// <summary>
    /// The GPU device was lost (a driver reset, update or crash), which every stream on it shares: all streams end, the
    /// adapters and devices are created again once the driver is back, and each stream restarts on its monitor.
    /// </summary>
    private async Task RecoverDeviceAsync(CancellationToken cancellationToken)
    {
        var lost = new List<SessionStream>();
        for (var i = 0; i < _streams.Length; i++)
        {
            if (Volatile.Read(ref _streams[i]) is { } stream)
            {
                lost.Add(stream);
                EndStream(stream, "GPU device lost; until then");
                await connection.Control.SendAsync(new StreamEnded(stream.Id, "The host's graphics driver restarted.", Replaced: true), cancellationToken);
            }
        }

        Console.WriteLine($"Session with {Who}: the GPU device was lost; waiting for the graphics driver.");
        var restored = new AgentMonitor?[lost.Count];
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                // Devices are created here, so a driver that is not back yet fails now rather than when the streams start.
                catalog.Reset();
                var now = catalog.Monitors();
                for (var i = 0; i < lost.Count; i++)
                {
                    restored[i] = now.Find(lost[i].Monitor.IsSame);
                    if (restored[i] is { } monitor)
                        catalog.Device(monitor);
                }

                if (Array.TrueForAll(restored, m => m is not null))
                    break;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Console.WriteLine($"The graphics driver is not back yet: {e.Message}");
                Array.Clear(restored);
            }

            if (Stopwatch.GetElapsedTime(started) > DeviceRecoveryTimeout)
                break;

            await Task.Delay(500, cancellationToken);
        }

        _monitors = TryListMonitors() ?? _monitors;
        await connection.Control.SendAsync(Offer(_monitors), cancellationToken);
        for (var i = 0; i < lost.Count; i++)
        {
            if (restored[i] is { } monitor)
                await ReplaceAsync(lost[i], monitor, cancellationToken);
            else
                await connection.Control.SendAsync(new StreamEnded(lost[i].Id, $"{lost[i].Monitor.Output.Name} did not come back after the graphics driver restarted."), cancellationToken);
        }
    }

    /// <summary>Starts a stream on <paramref name="monitor"/> in place of <paramref name="ended"/>, which the client was told is being replaced.</summary>
    private async Task ReplaceAsync(SessionStream ended, AgentMonitor monitor, CancellationToken cancellationToken)
    {
        var next = await TryCreateStreamAsync(
            monitor, null, $"[{ended.Label}] Could not restart", error => new StreamEnded(ended.Id, $"Could not restart {monitor.Output.Name}: {error}"), cancellationToken);
        if (next is null)
            return;

        await AnnounceAsync(next, ended.Id, cancellationToken);
        await StartWhenAcknowledgedAsync(next, cancellationToken);
    }

    /// <summary>The monitors attached now, or null; enumeration fails while a graphics driver restarts.</summary>
    private List<AgentMonitor>? TryListMonitors()
    {
        try
        {
            return catalog.Monitors();
        }
        catch (Exception e)
        {
            Console.WriteLine($"Could not list the monitors: {e.Message}");
            return null;
        }
    }

    private AgentMonitor? FindMonitor(AgentMonitor monitor) => TryListMonitors()?.Find(monitor.IsSame);

    /// <summary>
    /// Lists the monitors again. When they changed (one was attached, removed, moved or changed mode), running streams
    /// take the new positions for mouse mapping and the client gets the new list.
    /// </summary>
    private async Task CheckMonitorsAsync(CancellationToken cancellationToken)
    {
        if (TryListMonitors() is not { } now)
            return;

        if (now.Count == _monitors.Count && now.TrueForAll(m => _monitors.Any(old => old.Id == m.Id && old.Output == m.Output)))
            return;

        _monitors = now;
        for (var i = 0; i < _streams.Length; i++)
        {
            if (Volatile.Read(ref _streams[i]) is { } stream && now.Find(stream.Monitor.IsSame) is { } current)
                stream.Monitor = current;
        }

        Console.WriteLine($"Session with {Who}: the monitors changed; {now.Count} attached.");
        await connection.Control.SendAsync(Offer(now), cancellationToken);
    }

    /// <summary>Tells the client once when a monitor cannot be captured for a moment, as while a UAC prompt or the lock screen shows.</summary>
    private async Task NoticeUnavailableAsync(CancellationToken cancellationToken)
    {
        SessionStream? unavailable = null;
        for (var i = 0; i < _streams.Length && unavailable is null; i++)
        {
            if (Volatile.Read(ref _streams[i]) is { } stream && stream.Pipeline.UnavailableSince is var since and not 0 && Stopwatch.GetElapsedTime(since) > UnavailableNotice)
                unavailable = stream;
        }

        if (unavailable is null)
        {
            _unavailableNoticed = false;
            return;
        }

        if (_unavailableNoticed)
            return;

        _unavailableNoticed = true;
        var message = unavailable.Pipeline.SecureDesktop
            ? "The host shows a UAC prompt or the lock screen, which only the Quadrant service can capture. The picture comes back once it closes."
            : $"{unavailable.Monitor.Output.Name} cannot be captured right now. The picture comes back once it can.";
        Console.WriteLine($"Session with {Who}: {message}");
        await connection.Control.SendAsync(new Notice(message), cancellationToken);
    }

    /// <summary>
    /// Creates a stream on the monitor as it is now, since it may have moved or changed mode since it was listed. When
    /// that fails, logs it after <paramref name="log"/> and sends the client <paramref name="failure"/>.
    /// </summary>
    private async Task<SessionStream?> TryCreateStreamAsync(
        AgentMonitor monitor, SessionStream? leaving, string log, Func<string, ControlMessage> failure, CancellationToken cancellationToken)
    {
        try
        {
            var current = catalog.Find(monitor) ?? throw new InvalidOperationException($"{monitor.Output.Name} is no longer attached.");
            return CreateStream(current, leaving);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Console.WriteLine($"{log}: {e.Message}");
            await connection.Control.SendAsync(failure(e.Message), cancellationToken);
            return null;
        }
    }

    /// <summary>Sends the host's cursor whenever it changes, from a thread of its own that follows the input desktop.</summary>
    private Task CursorLoopAsync(CancellationToken cancellationToken) => Task.Factory.StartNew(
        () =>
        {
            using var watcher = new CursorWatcher();
            while (!cancellationToken.WaitHandle.WaitOne(CursorIntervalMilliseconds))
            {
                if (!watcher.Poll(out var shape, out var state))
                    continue;

                if (shape is not null)
                    connection.Control.SendAsync(shape, cancellationToken).AsTask().GetAwaiter().GetResult();

                connection.Control.SendAsync(state, cancellationToken).AsTask().GetAwaiter().GetResult();
            }

            cancellationToken.ThrowIfCancellationRequested();
        },
        cancellationToken,
        TaskCreationOptions.LongRunning,
        TaskScheduler.Default);

    private SharedClipboard? OpenClipboard()
    {
        try
        {
            return new SharedClipboard();
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            Console.WriteLine($"Session with {Who}: the clipboard is not shared: {e.Message}");
            return null;
        }
    }

    /// <summary>Sends the host's clipboard to the client whenever another program changes it, and puts the client's on it.</summary>
    private async Task ShareClipboardAsync(SharedClipboard clipboard, CancellationToken cancellationToken)
    {
        var link = new ClipboardLink();
        clipboard.Changed += OnChanged;
        try
        {
            await link.ReceiveAsync(connection, TakeAsync, cancellationToken);
        }
        finally
        {
            clipboard.Changed -= OnChanged;
        }

        async void OnChanged()
        {
            try
            {
                if (await clipboard.ReadAsync() is { } content)
                    await link.SendAsync(connection, content, cancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                // Raised from the clipboard's window, which an exception must not reach.
                Console.WriteLine($"Session with {Who}: the host's clipboard could not be sent: {e.Message}");
            }
        }

        async Task TakeAsync(ClipboardContent content)
        {
            try
            {
                await clipboard.WriteAsync(content);
            }
            catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception)
            {
                Console.WriteLine($"Session with {Who}: the client's clipboard could not be put on the host's: {e.Message}");
            }
        }
    }

    public void OnInput(ReadOnlySpan<byte> body) => _input?.Apply(body);

    public bool TryMap(byte stream, int x, int y, out int desktopX, out int desktopY)
    {
        desktopX = desktopY = 0;
        if (Volatile.Read(ref _streams[stream]) is not { } s)
            return false;

        // The stream's picture covers its monitor.
        var output = s.Monitor.Output;
        desktopX = output.Left + (int)((long)x * output.Width / Math.Max(s.Pipeline.Width, 1));
        desktopY = output.Top + (int)((long)y * output.Height / Math.Max(s.Pipeline.Height, 1));
        return true;
    }

    public void OnClientAddress(SocketAddress address) =>
        Console.WriteLine($"Client media address: {new IPEndPoint(IPAddress.IPv6Any, 0).Create(address)}");

    public void OnFeedback(long intervalMicros, ReadOnlySpan<StreamFeedback> streams)
    {
        foreach (var feedback in streams)
            Volatile.Read(ref _streams[feedback.Stream])?.Record(feedback);

        if (_controller!.OnFeedback(WireClock.Now, intervalMicros, streams))
            ApplyBitrate();
    }

    public void OnRecovery(byte id, in RecoveryRequest request)
    {
        if (Volatile.Read(ref _streams[id]) is not { } stream || request.LostFrame <= stream.HandledThrough)
            return;

        // Every frame submitted so far may predict from the lost one; a later loss needs its own recovery.
        stream.Pipeline.RecoverFrom(request.LastGoodFrame);
        stream.HandledThrough = stream.Pipeline.FramesSubmitted - 1;
        Interlocked.Increment(ref stream.Recoveries);
    }

    private void ApplyBitrate()
    {
        if (_controller is not { } controller)
            return;

        var totalPixelRate = TotalPixelRate();
        for (var i = 0; i < _streams.Length; i++)
        {
            if (Volatile.Read(ref _streams[i]) is not { } stream)
                continue;

            stream.Pipeline.SetBitrate(BitrateController.Share(controller.TargetBps, stream.PixelRate, totalPixelRate));
            stream.Packetizer.FecPercent = controller.FecPercent;
        }
    }

    private double TotalPixelRate()
    {
        var total = 0.0;
        for (var i = 0; i < _streams.Length; i++)
            total += Volatile.Read(ref _streams[i])?.PixelRate ?? 0;

        return total;
    }

    private static double PixelRate(AgentMonitor monitor, uint frameRate) => (double)monitor.Output.Width * monitor.Output.Height * Math.Max(frameRate, 1);

    private static string Describe(Exception e) => e switch
    {
        SessionEndedException or QuicException => e.Message,
        _ => "the client disconnected.",
    };

    /// <summary>The client said why it left, or went silent.</summary>
    /// <param name="clientLeft">The client ended the session itself, rather than going silent.</param>
    private sealed class SessionEndedException(string message, bool clientLeft = false) : Exception(message)
    {
        public bool ClientLeft => clientLeft;
    }

    private sealed class SessionStream(byte id, AgentMonitor monitor, StreamPipeline pipeline, StreamMonitor metrics, VideoPacketizer packetizer, double pixelRate)
    {
        private readonly TaskCompletionSource _acknowledged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lock _lock = new();
        private long _bytesAtLastLine;
        private long _lastLine = Stopwatch.GetTimestamp();
        private long _packetsLost;
        private long _framesRepaired;
        private long _framesLost;
        private long _maxQueue;
        private int _recoveriesAtLastLine;

        public byte Id { get; } = id;
        /// <summary>Updated when the monitor moves on the desktop, since the mouse maps onto its position.</summary>
        public AgentMonitor Monitor { get; set; } = monitor;
        public StreamPipeline Pipeline { get; } = pipeline;
        public StreamMonitor Metrics { get; } = metrics;
        public VideoPacketizer Packetizer { get; } = packetizer;
        public double PixelRate { get; } = pixelRate;
        public AllocationTracker Allocations { get; } = new();
        public string Label => $"#{Id} {Monitor.Label}";

        /// <summary>Losses at or before this frame are already being recovered; written on the media thread.</summary>
        public long HandledThrough = -1;

        public int Recoveries;

        /// <summary>Completes once the client's feedback lists this stream.</summary>
        public Task Acknowledged => _acknowledged.Task;

        public void Record(in StreamFeedback feedback)
        {
            _acknowledged.TrySetResult();
            lock (_lock)
            {
                _packetsLost += feedback.PacketsLost;
                _framesRepaired += feedback.FramesRepaired;
                _framesLost += feedback.FramesLost;
                _maxQueue = Math.Max(_maxQueue, feedback.QueueDelayMicros);
            }
        }

        public string TakeNetworkLine(BitrateController controller)
        {
            var bytes = Packetizer.BytesSent;
            var now = Stopwatch.GetTimestamp();
            var sentMbps = (bytes - _bytesAtLastLine) * 8 / 1e6 / Stopwatch.GetElapsedTime(_lastLine, now).TotalSeconds;
            _bytesAtLastLine = bytes;
            _lastLine = now;
            var recoveries = Volatile.Read(ref Recoveries);
            var newRecoveries = recoveries - _recoveriesAtLastLine;
            _recoveriesAtLastLine = recoveries;
            long packetsLost, framesRepaired, framesLost, maxQueue;
            lock (_lock)
            {
                (packetsLost, framesRepaired, framesLost, maxQueue) = (_packetsLost, _framesRepaired, _framesLost, _maxQueue);
                _packetsLost = _framesRepaired = _framesLost = _maxQueue = 0;
            }

            return $"sent {sentMbps:F1} Mbps (target {controller.TargetBps / 1e6:F1}), FEC {controller.FecPercent}%, client lost {packetsLost} pkt, repaired {framesRepaired}, lost {framesLost} frames, {newRecoveries} recoveries, queue {maxQueue / 1000.0:F1} ms";
        }
    }
}
