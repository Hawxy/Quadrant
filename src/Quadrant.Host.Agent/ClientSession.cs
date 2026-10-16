using System.Diagnostics;
using System.Net;
using System.Net.Quic;
using Quadrant.Input;
using Quadrant.Protocol;
using Quadrant.Transport.Congestion;
using Quadrant.Transport.Control;
using Quadrant.Transport.Media;

namespace Quadrant.Host.Agent;

/// <summary>
/// One connected client: offers the monitors, streams the ones it asks for over the session's media channel (opening,
/// switching and closing streams as the client asks), steers each stream from the client's feedback (bitrate, FEC,
/// recovery), replays the client's keyboard and mouse, and tells the client which cursor to show, until the client
/// leaves or the agent stops.
/// </summary>
internal sealed class ClientSession(HostConnection connection, MonitorCatalog catalog, MediaSocket media, ServeOptions options, AgentLifetime lifetime) : IHostMediaEvents, IInputLayout
{
    private static readonly TimeSpan CursorInterval = TimeSpan.FromMilliseconds(16);

    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MediaTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ClientSilence = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AcknowledgeTimeout = TimeSpan.FromSeconds(1);

    private readonly SessionStream?[] _streams = new SessionStream?[256];

    /// <summary>Serializes opening and ending streams between the control and supervise loops.</summary>
    private readonly SemaphoreSlim _streamsLock = new(1, 1);
    private IReadOnlyList<AgentMonitor> _monitors = [];
    private HostMediaChannel? _channel;
    private InputInjector? _input;
    private BitrateController? _controller;
    private int _maxDatagram;
    private int _nextStreamId;

    private string Who => $"{connection.ClientName} ({connection.RemoteEndPoint})";

    public async Task RunAsync()
    {
        var control = connection.Control;
        using var session = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        try
        {
            var monitors = catalog.Monitors();
            _monitors = monitors;
            var offered = new List<MonitorInfo>(monitors.Count);
            foreach (var m in monitors)
                offered.Add(new MonitorInfo(m.Id, m.Output.Name, (uint)m.Output.Width, (uint)m.Output.Height, m.Output.RefreshRate * 1000, m.Output.IsPrimary));

            await control.SendAsync(new MonitorList(offered), session.Token);
            using var startTimeout = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
            startTimeout.CancelAfter(StartTimeout);
            var start = await control.ReceiveAsync<StartStreams>(startTimeout.Token);
            var selected = new List<AgentMonitor>();
            foreach (var id in start.MonitorIds)
            {
                if (monitors.Find(m => m.Id == id) is not { } monitor)
                    throw new ControlProtocolException($"The host has no monitor {id}.");

                selected.Add(monitor);
            }

            if (selected.Count == 0)
                throw new ControlProtocolException("Choose at least one monitor to stream.");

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
            _channel = new HostMediaChannel(media, hostToClient, clientToHost, this);
            _channel.Start();
            await control.SendAsync(new SessionStarted((ushort)media.Port, hostToClient, clientToHost), session.Token);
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

            var controlLoop = ControlLoopAsync(session.Token);
            var superviseLoop = SuperviseAsync(session.Token);
            var cursorLoop = CursorLoopAsync(session.Token);
            var ended = await Task.WhenAny(controlLoop, superviseLoop, cursorLoop);
            await session.CancelAsync();

            // Every loop must finish before the streams are torn down; the first to end says why.
            await Task.WhenAll(controlLoop, superviseLoop, cursorLoop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await ended;
        }
        catch (Exception e) when (e is ControlProtocolException or InvalidDataException)
        {
            Console.WriteLine($"Session with {Who} failed: {e.Message}");
            await control.SendErrorAsync(e.Message);
        }
        catch (Exception e) when (e is SessionEndedException or OperationCanceledException or QuicException or EndOfStreamException or IOException)
        {
            Console.WriteLine(lifetime.IsStopping ? $"Ending the session with {Who}: the agent is stopping." : $"Session with {Who} ended: {Describe(e)}");
            if (lifetime.IsStopping)
                await control.SendErrorAsync("The host is shutting down.");
        }
        finally
        {
            for (var i = 0; i < _streams.Length; i++)
            {
                if (_streams[i] is { } stream)
                    EndStream(stream, "Total");
            }

            _channel?.Dispose();
            _input?.ReleaseAll();
            _streamsLock.Dispose();
        }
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
                case OpenStream open:
                    await OpenStreamAsync(open, cancellationToken);
                    break;
                case CloseStream close:
                    await CloseStreamAsync(close.StreamId, cancellationToken);
                    break;
                case SetBitrate bitrate:
                    var maxBps = Math.Min((long)(options.MaxMbps * 1_000_000), bitrate.MaxBitrateKbps * 1000L);
                    _controller!.SetMaximum(maxBps);
                    Console.WriteLine($"Session with {Who}: the client set the ceiling to {maxBps / 1e6:F0} Mbps.");
                    break;
                case ErrorMessage error:
                    throw new SessionEndedException(error.Message);
            }
        }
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

    /// <summary>Prints a line per stream each second, restarts streams after mode changes, and watches for a silent client.</summary>
    private async Task SuperviseAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            if (Stopwatch.GetElapsedTime(_channel!.LastClientPacket) > ClientSilence)
                throw new SessionEndedException($"nothing arrived from the client for {ClientSilence.TotalSeconds:F0} s.");

            await _streamsLock.WaitAsync(cancellationToken);
            try
            {
                for (var i = 0; i < _streams.Length; i++)
                {
                    if (Volatile.Read(ref _streams[i]) is not { } stream)
                        continue;

                    var pipeline = stream.Pipeline;
                    if (pipeline.State is StreamState.Stopped or StreamState.Faulted)
                    {
                        await EndStoppedStreamAsync(stream, cancellationToken);
                        continue;
                    }

                    Console.WriteLine($"[{stream.Label}] {StatusLine.Format(pipeline, stream.Metrics.Latest, stream.Allocations)}  | {stream.TakeNetworkLine(_controller!)}");
                }
            }
            finally
            {
                _streamsLock.Release();
            }
        }
    }

    /// <summary>Ends a stream whose pipeline stopped; after a mode change a new stream takes its place.</summary>
    private async Task EndStoppedStreamAsync(SessionStream stream, CancellationToken cancellationToken)
    {
        var reason = stream.Pipeline.StopReason ?? "Stopped";
        var modeChanged = stream.Pipeline.ModeChanged;
        EndStream(stream, modeChanged ? "Restarting after a mode change; until then" : reason);
        await connection.Control.SendAsync(new StreamEnded(stream.Id, reason, Replaced: modeChanged), cancellationToken);
        if (!modeChanged)
            return;

        var next = await TryCreateStreamAsync(
            stream.Monitor, null, $"[{stream.Label}] Could not restart", error => new StreamEnded(stream.Id, $"Could not restart after a mode change: {error}"), cancellationToken);
        if (next is null)
            return;

        await AnnounceAsync(next, stream.Id, cancellationToken);
        await StartWhenAcknowledgedAsync(next, cancellationToken);
    }

    /// <summary>
    /// Creates a stream on the monitor as it is now, since it may have moved or changed mode since the session
    /// started. When that fails, logs it after <paramref name="log"/> and sends the client <paramref name="failure"/>.
    /// </summary>
    private async Task<SessionStream?> TryCreateStreamAsync(
        AgentMonitor monitor, SessionStream? leaving, string log, Func<string, ControlMessage> failure, CancellationToken cancellationToken)
    {
        try
        {
            return CreateStream(catalog.Monitors().Find(m => m.Id == monitor.Id) ?? monitor, leaving);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Console.WriteLine($"{log}: {e.Message}");
            await connection.Control.SendAsync(failure(e.Message), cancellationToken);
            return null;
        }
    }

    /// <summary>Sends the host's cursor whenever it changes.</summary>
    private async Task CursorLoopAsync(CancellationToken cancellationToken)
    {
        var watcher = new CursorWatcher();
        using var timer = new PeriodicTimer(CursorInterval);
        while (await timer.WaitForNextTickAsync(cancellationToken))
        {
            if (!watcher.Poll(out var shape, out var state))
                continue;

            if (shape is not null)
                await connection.Control.SendAsync(shape, cancellationToken);

            await connection.Control.SendAsync(state, cancellationToken);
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
    private sealed class SessionEndedException(string message) : Exception(message);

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
        public AgentMonitor Monitor { get; } = monitor;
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
