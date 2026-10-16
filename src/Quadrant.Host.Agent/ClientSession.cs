using System.Diagnostics;
using System.Net;
using System.Net.Quic;
using Quadrant.Protocol;
using Quadrant.Transport.Congestion;
using Quadrant.Transport.Control;
using Quadrant.Transport.Media;

namespace Quadrant.Host.Agent;

/// <summary>
/// One connected client: offers the monitors, streams the ones it asks for over the session's media channel, and
/// steers each stream from the client's feedback (bitrate, FEC, recovery) until the client leaves or the agent stops.
/// </summary>
internal sealed class ClientSession(HostConnection connection, MonitorCatalog catalog, MediaSocket media, ServeOptions options, AgentLifetime lifetime) : IHostMediaEvents
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MediaTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ClientSilence = TimeSpan.FromSeconds(5);
    private const int StatusIntervalMilliseconds = 50;

    private readonly SessionStream?[] _streams = new SessionStream?[256];
    private readonly List<AgentMonitor> _selected = [];
    private HostMediaChannel? _channel;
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
            var offered = new List<MonitorInfo>(monitors.Count);
            foreach (var m in monitors)
                offered.Add(new MonitorInfo(m.Id, m.Output.Name, (uint)m.Output.Width, (uint)m.Output.Height, m.Output.RefreshRate * 1000, m.Output.IsPrimary));

            await control.SendAsync(new MonitorList(offered), session.Token);
            using var startTimeout = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
            startTimeout.CancelAfter(StartTimeout);
            var start = await control.ReceiveAsync<StartStreams>(startTimeout.Token);
            foreach (var id in start.MonitorIds)
            {
                if (monitors.Find(m => m.Id == id) is not { } monitor)
                    throw new ControlProtocolException($"The host has no monitor {id}.");

                _selected.Add(monitor);
            }

            if (_selected.Count == 0)
                throw new ControlProtocolException("Choose at least one monitor to stream.");

            var maxBps = (long)(options.MaxMbps * 1_000_000);
            if (start.MaxBitrateKbps > 0)
                maxBps = Math.Min(maxBps, start.MaxBitrateKbps * 1000L);

            _controller = new BitrateController(maxBps, (long)(options.MinMbps * 1_000_000), start.FecPercent);
            _maxDatagram = Math.Clamp((int)start.MaxDatagram, 576, 1472);

            var hostToClient = PacketCipher.NewKey();
            var clientToHost = PacketCipher.NewKey();
            _channel = new HostMediaChannel(media, hostToClient, clientToHost, this);
            _channel.Start();
            await control.SendAsync(new SessionStarted((ushort)media.Port, hostToClient, clientToHost), session.Token);
            if (!await WaitForMediaAsync(session.Token))
                throw new ControlProtocolException($"No media datagrams arrived from the client within {MediaTimeout.TotalSeconds:F0} s; check that the host's firewall allows UDP port {media.Port}.");

            Console.WriteLine($"Session with {Who}: {_selected.Count} stream(s), up to {maxBps / 1e6:F0} Mbps, FEC {start.FecPercent}%, datagrams of {_maxDatagram} bytes.");
            foreach (var monitor in _selected)
                await StartStreamAsync(monitor, session.Token);

            var controlLoop = ControlLoopAsync(session.Token);
            var superviseLoop = SuperviseAsync(session.Token);
            var ended = await Task.WhenAny(controlLoop, superviseLoop);
            await session.CancelAsync();
            await ended;
        }
        catch (Exception e) when (e is ControlProtocolException or InvalidDataException)
        {
            Console.WriteLine($"Session with {Who} failed: {e.Message}");
            await control.SendErrorAsync(e.Message);
        }
        catch (Exception e) when (e is OperationCanceledException or QuicException or EndOfStreamException or IOException)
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
        }
    }

    private async Task<bool> WaitForMediaAsync(CancellationToken cancellationToken)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(MediaTimeout.TotalSeconds * Stopwatch.Frequency);
        while (_channel!.ClientAddress is null && Stopwatch.GetTimestamp() < deadline)
            await Task.Delay(10, cancellationToken);

        return _channel.ClientAddress is not null;
    }

    private async Task StartStreamAsync(AgentMonitor monitor, CancellationToken cancellationToken)
    {
        if (_nextStreamId > byte.MaxValue)
            throw new ControlProtocolException("The session ran out of stream ids.");

        var id = (byte)_nextStreamId++;
        var pixelRate = PixelRate(monitor, monitor.Output.RefreshRate);
        var settings = options.Encoder.Settings(BitrateController.Share(_controller!.TargetBps, pixelRate, TotalPixelRate() + pixelRate));

        // A key frame can fill the VBV at the session's full rate.
        var largestFrame = _controller.TargetBps / 8.0 / Math.Max(monitor.Output.RefreshRate, 30) * settings.VbvFrames;
        var packetizer = _channel!.CreateStream(id, _maxDatagram, _controller.FecPercent, (int)Math.Clamp(largestFrame, 256 * 1024, 8 * 1024 * 1024), out var cipher);
        var metrics = new StreamMonitor();
        StreamPipeline pipeline;
        try
        {
            pipeline = new StreamPipeline(monitor.Adapter, catalog.Device(monitor), monitor.Output.Index, settings, new NetworkSink(packetizer, metrics));
        }
        catch
        {
            metrics.Dispose();
            cipher.Dispose();
            throw;
        }

        var stream = new SessionStream(id, monitor, pipeline, metrics, packetizer, cipher, PixelRate(monitor, pipeline.FrameRate));
        Volatile.Write(ref _streams[id], stream);
        ApplyBitrate();
        await connection.Control.SendAsync(
            new StreamStarted(id, monitor.Id, pipeline.Width, pipeline.Height, pipeline.FrameRate, (uint)(pipeline.RefreshRate * 1000), (uint)(ShareOf(stream.PixelRate) / 1000)), cancellationToken);
        Console.WriteLine($"[{stream.Label}] {pipeline.Width}x{pipeline.Height} at {pipeline.RefreshRate:F2} Hz, {ShareOf(stream.PixelRate) / 1e6:F1} Mbps at {pipeline.FrameRate} fps");

        // The client lists a stream in its feedback once it can receive it; starting earlier would lose the key frame.
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
        while (!stream.Acknowledged && Stopwatch.GetTimestamp() < deadline)
            await Task.Delay(5, cancellationToken);

        pipeline.Start();
    }

    private void EndStream(SessionStream stream, string reason)
    {
        Volatile.Write(ref _streams[stream.Id], null);
        stream.Pipeline.Stop();
        var total = stream.Metrics.Total.Summarize();
        Console.WriteLine($"[{stream.Label}] {reason}: {total.Frames} frames in {total.Seconds:F1} s, {total}, {stream.Recoveries} recoveries");
        stream.Pipeline.Dispose();
        stream.Metrics.Dispose();
        stream.Cipher.Dispose();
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
                case ErrorMessage error:
                    throw new EndOfStreamException(error.Message);
            }
        }
    }

    /// <summary>Sends stream status, prints a line per stream each second, restarts streams after mode changes, and watches for a silent client.</summary>
    private async Task SuperviseAsync(CancellationToken cancellationToken)
    {
        var lastLines = Stopwatch.GetTimestamp();
        while (true)
        {
            await Task.Delay(StatusIntervalMilliseconds, cancellationToken);
            for (var i = 0; i < _streams.Length; i++)
            {
                if (Volatile.Read(ref _streams[i]) is { } stream)
                    _channel!.SendStatus(stream.Id, stream.Packetizer.NewestFrame);
            }

            if (Stopwatch.GetElapsedTime(_channel!.LastClientPacket) > ClientSilence)
                throw new EndOfStreamException($"nothing arrived from the client for {ClientSilence.TotalSeconds:F0} s.");

            if (Stopwatch.GetElapsedTime(lastLines) < TimeSpan.FromSeconds(1))
                continue;

            lastLines = Stopwatch.GetTimestamp();
            for (var i = 0; i < _streams.Length; i++)
            {
                if (Volatile.Read(ref _streams[i]) is not { } stream)
                    continue;

                var pipeline = stream.Pipeline;
                if (pipeline.State is StreamState.Stopped or StreamState.Faulted)
                {
                    var reason = pipeline.StopReason ?? "Stopped";
                    var modeChanged = pipeline.ModeChanged;
                    EndStream(stream, modeChanged ? "Restarting after a mode change; until then" : reason);
                    await connection.Control.SendAsync(new StreamEnded(stream.Id, reason), cancellationToken);
                    if (modeChanged)
                        await StartStreamAsync(stream.Monitor, cancellationToken);

                    continue;
                }

                Console.WriteLine($"[{stream.Label}] {StatusLine.Format(pipeline, stream.Metrics.Latest, stream.Allocations)}  | {stream.TakeNetworkLine(_controller!)}");
            }
        }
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

        for (var i = 0; i < _streams.Length; i++)
        {
            if (Volatile.Read(ref _streams[i]) is not { } stream)
                continue;

            stream.Pipeline.SetBitrate(ShareOf(stream.PixelRate));
            stream.Packetizer.FecPercent = controller.FecPercent;
        }
    }

    /// <summary>A registered stream's share of the session bitrate.</summary>
    private long ShareOf(double pixelRate) => BitrateController.Share(_controller!.TargetBps, pixelRate, TotalPixelRate());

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
        EndOfStreamException { Message: var m } when m.Length > 0 && !m.StartsWith("Unable to read", StringComparison.Ordinal) => m,
        QuicException quic => quic.Message,
        _ => "the client disconnected.",
    };

    private sealed class SessionStream(byte id, AgentMonitor monitor, StreamPipeline pipeline, StreamMonitor metrics, VideoPacketizer packetizer, PacketCipher cipher, double pixelRate)
    {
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
        public PacketCipher Cipher { get; } = cipher;
        public double PixelRate { get; } = pixelRate;
        public AllocationTracker Allocations { get; } = new();
        public string Label => $"#{Id} {Monitor.Label}";

        /// <summary>Losses at or before this frame are already being recovered; written on the media thread.</summary>
        public long HandledThrough = -1;

        public int Recoveries;

        private volatile bool _acknowledged;

        /// <summary>True once the client's feedback lists this stream.</summary>
        public bool Acknowledged => _acknowledged;

        public void Record(in StreamFeedback feedback)
        {
            _acknowledged = true;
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
            lock (_lock)
            {
                var line = $"sent {sentMbps:F1} Mbps (target {controller.TargetBps / 1e6:F1}), FEC {controller.FecPercent}%, client lost {_packetsLost} pkt, repaired {_framesRepaired}, lost {_framesLost} frames, {newRecoveries} recoveries, queue {_maxQueue / 1000.0:F1} ms";
                _packetsLost = _framesRepaired = _framesLost = _maxQueue = 0;
                return line;
            }
        }
    }
}
