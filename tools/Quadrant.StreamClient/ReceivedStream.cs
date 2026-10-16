using System.Diagnostics;
using Quadrant.Codec.Av1;
using Quadrant.Core.Metrics;
using Quadrant.Protocol;
using Quadrant.Transport.Media;

namespace Quadrant.StreamClient;

/// <summary>
/// Host-to-client clock offset from pings over the control stream. Each sample is off by up to half its round trip,
/// so the offset comes from the sample with the smallest round trip among the latest <see cref="Window"/>.
/// </summary>
internal sealed class ClockSync
{
    public const int Window = 16;

    /// <summary>Samples needed before the offset is used.</summary>
    public const int Needed = 4;

    private readonly Lock _lock = new();
    private readonly (long RoundTrip, long Offset)[] _samples = new (long, long)[Window];
    private int _count;
    private long _offset;
    private volatile bool _synced;

    /// <summary>Host clock minus client clock, in microseconds.</summary>
    public long OffsetMicros => Volatile.Read(ref _offset);

    public bool Synced => _synced;

    public long RoundTripMicros { get; private set; }

    public void OnPong(long clientSent, long hostMicros, long clientReceived)
    {
        var roundTrip = clientReceived - clientSent;
        lock (_lock)
        {
            RoundTripMicros = roundTrip;
            _samples[_count++ % Window] = (roundTrip, hostMicros - (clientSent + (roundTrip / 2)));
            var best = _samples[0];
            for (var i = 1; i < Math.Min(_count, Window); i++)
            {
                if (_samples[i].RoundTrip < best.RoundTrip)
                    best = _samples[i];
            }

            Volatile.Write(ref _offset, best.Offset);
            _synced = _count >= Needed;
        }
    }
}

/// <summary>
/// One stream on the client: measures each delivered frame and writes it to an IVF file. Frames arrive on the media
/// receive thread; a summary for each second is published for the console.
/// </summary>
internal sealed class ReceivedStream : IVideoFrameSink, IDisposable
{
    /// <summary>Frames slower than this from present to received are printed, up to 20 per stream.</summary>
    private const long SlowFrameMicros = 50_000;

    private readonly ClockSync _clock;
    private int _slowFrames;
    private readonly IvfWriter? _ivf;
    private readonly Lock _lock = new();
    private readonly LatencyHistogram _presentToReceived = new();
    private readonly LatencyHistogram _outputToReceived = new();
    private readonly LatencyHistogram _totalPresentToReceived = new();
    private long _windowStart;
    private long _windowFrames;
    private long _windowBytes;
    private long _windowKeys;
    private Summary _latest;

    public ReceivedStream(StreamStarted started, ClockSync clock, string? outputPath)
    {
        Started = started;
        _clock = clock;
        if (outputPath is not null)
            _ivf = new IvfWriter(File.Create(outputPath), (ushort)started.Width, (ushort)started.Height, 1, started.FrameRate);
    }

    public StreamStarted Started { get; }

    public VideoReassembler? Reassembler { get; set; }

    public long Frames { get; private set; }

    public Summary Latest
    {
        get
        {
            lock (_lock)
                return _latest;
        }
    }

    public long TotalPresentToReceivedP50 => _totalPresentToReceived.PercentileMicroseconds(50);

    public long TotalPresentToReceivedP99 => _totalPresentToReceived.PercentileMicroseconds(99);

    public void OnFrame(in ReceivedFrame frame, ReadOnlySpan<byte> temporalUnit)
    {
        var offset = _clock.OffsetMicros;
        var complete = WireClock.ToMicros(frame.CompleteTimestamp) + offset;
        var synced = _clock.Synced;
        if (synced && complete - frame.Info.PresentMicros > SlowFrameMicros && _slowFrames++ < 20)
        {
            Console.WriteLine($"[#{Started.StreamId}] slow frame {frame.Index}: present to output {(frame.Info.OutputMicros - frame.Info.PresentMicros) / 1000.0:F1} ms, " +
                $"output to complete {(complete - frame.Info.OutputMicros) / 1000.0:F1} ms, first packet to complete {(frame.CompleteTimestamp - frame.FirstPacketTimestamp) * 1000.0 / Stopwatch.Frequency:F1} ms, " +
                $"{frame.Packets} packets{(frame.Repaired ? ", repaired" : "")}{(frame.Info.IsKeyFrame ? ", key" : "")}");
        }

        // Latency needs the clocks lined up; frames before that are only counted.
        if (synced)
        {
            _presentToReceived.RecordMicroseconds(complete - frame.Info.PresentMicros);
            _totalPresentToReceived.RecordMicroseconds(complete - frame.Info.PresentMicros);
            _outputToReceived.RecordMicroseconds(complete - frame.Info.OutputMicros);
        }

        _ivf?.WriteFrame(temporalUnit, (ulong)frame.Index);
        Frames++;
        _windowFrames++;
        _windowBytes += temporalUnit.Length;
        if (frame.Info.IsKeyFrame)
            _windowKeys++;

        if (_windowStart == 0)
            _windowStart = frame.CompleteTimestamp;

        var elapsed = frame.CompleteTimestamp - _windowStart;
        if (elapsed < Stopwatch.Frequency)
            return;

        var seconds = (double)elapsed / Stopwatch.Frequency;
        var summary = new Summary(
            frame.CompleteTimestamp,
            _windowFrames / seconds,
            _windowBytes * 8 / seconds / 1e6,
            _windowKeys,
            _presentToReceived.PercentileMicroseconds(50),
            _presentToReceived.PercentileMicroseconds(99),
            _outputToReceived.PercentileMicroseconds(50));
        lock (_lock)
            _latest = summary;

        _presentToReceived.Reset();
        _outputToReceived.Reset();
        _windowStart = frame.CompleteTimestamp;
        _windowFrames = _windowBytes = _windowKeys = 0;
    }

    public void Dispose() => _ivf?.Dispose();

    /// <param name="PresentToReceivedP50">From the host's desktop present to the complete frame here, in host-clock microseconds.</param>
    /// <param name="OutputToReceivedP50">From the host finishing the encode to the complete frame here: packetizing and the network.</param>
    public readonly record struct Summary(long Timestamp, double FramesPerSecond, double Mbps, long KeyFrames, long PresentToReceivedP50, long PresentToReceivedP99, long OutputToReceivedP50);
}
