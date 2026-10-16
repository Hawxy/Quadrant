using System.Net.Quic;
using Quadrant.Protocol;

namespace Quadrant.Transport.Control;

/// <summary>
/// Host-to-client clock offset from <see cref="Ping"/>s over the control stream. Each sample is off by up to half its
/// round trip, so the offset comes from the sample with the smallest round trip among the latest <see cref="Window"/>.
/// </summary>
public sealed class ClockSync
{
    public const int Window = 16;

    /// <summary>Samples needed before the offset is used.</summary>
    public const int Needed = 4;

    private readonly Lock _lock = new();
    private readonly (long RoundTrip, long Offset)[] _samples = new (long, long)[Window];
    private int _count;
    private long _offset;

    /// <summary>Host clock minus client clock, in microseconds.</summary>
    public long OffsetMicros => Volatile.Read(ref _offset);

    public bool Synced => Volatile.Read(ref _count) >= Needed;

    public long RoundTripMicros { get; private set; }

    /// <summary>Pings every 20 ms until the window is full, then twice a second, until cancelled or the connection closes.</summary>
    public static async Task PingAsync(ControlChannel control, CancellationToken cancellationToken)
    {
        try
        {
            for (var sent = 0; !cancellationToken.IsCancellationRequested; sent++)
            {
                await control.SendAsync(new Ping(WireClock.Now), cancellationToken).ConfigureAwait(false);
                await Task.Delay(sent < Window ? 20 : 500, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or QuicException or ObjectDisposedException)
        {
        }
    }

    public void OnPong(long clientSent, long hostMicros, long clientReceived)
    {
        var roundTrip = clientReceived - clientSent;
        lock (_lock)
        {
            RoundTripMicros = roundTrip;
            _samples[_count % Window] = (roundTrip, hostMicros - (clientSent + (roundTrip / 2)));
            var best = _samples[0];
            for (var i = 1; i < Math.Min(_count + 1, Window); i++)
            {
                if (_samples[i].RoundTrip < best.RoundTrip)
                    best = _samples[i];
            }

            Volatile.Write(ref _offset, best.Offset);
            Volatile.Write(ref _count, _count + 1);
        }
    }
}
