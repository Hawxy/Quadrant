using Quadrant.Protocol;

namespace Quadrant.Transport.Congestion;

/// <summary>
/// Sets one session's total video bitrate and FEC level from the client's feedback, in the style of delay-based
/// congestion control. A queue that keeps growing on the path, or packet loss above 10%, cuts the rate by 15% (at
/// most every 300 ms). One second after the last cut, the rate climbs about 10% a second back towards the maximum.
/// Loss between 2% and 10% stops it climbing past the rate a queue last cut it from, since random loss (Wi-Fi) is
/// neither relieved by sending less nor caused by sending more; parity, which follows the smoothed loss, deals with
/// it. Single-threaded.
/// </summary>
public sealed class BitrateController
{
    private const double DecreaseFactor = 0.85;
    private const double IncreasePerSecond = 0.10;
    private const long DecreaseSpacingMicros = 300_000;
    private const long HoldAfterDecreaseMicros = 1_000_000;
    private const double LossSmoothing = 0.2;
    private const double HeavyLoss = 0.10;
    private const double ModerateLoss = 0.02;
    private const int MaxFecPercent = 50;

    private readonly long _floorBps;
    private readonly int _fecFloor;
    private long _maxBps;
    private long _minBps;
    private long _requestedMax;
    private double _target;

    /// <summary>The highest rate loss between 2% and 10% may climb to: where a queue last cut from, or where heavy loss cut to.</summary>
    private double _lossCeiling;
    private long _lastDecrease = long.MinValue / 2;
    private int _queueIntervals;

    /// <param name="fecFloorPercent">Parity percentage with no loss.</param>
    public BitrateController(long maxBps, long minBps, int fecFloorPercent)
    {
        _maxBps = maxBps;
        _floorBps = minBps;
        _minBps = Math.Min(minBps, maxBps);
        _fecFloor = Math.Clamp(fecFloorPercent, 0, MaxFecPercent);
        _target = maxBps;
        _lossCeiling = maxBps;
        TargetBps = maxBps;
        FecPercent = _fecFloor;
    }

    /// <summary>Queue growth above this, over two feedback intervals in a row, counts as congestion.</summary>
    public const long QueueThresholdMicros = 10_000;

    public long TargetBps { get; private set; }

    public int FecPercent { get; private set; }

    /// <summary>Smoothed fraction of packets lost before FEC.</summary>
    public double Loss { get; private set; }

    public long Decreases { get; private set; }

    /// <summary>A new ceiling, which the rate jumps to with the next feedback report; any thread.</summary>
    public void SetMaximum(long maxBps) => Interlocked.Exchange(ref _requestedMax, Math.Max(maxBps, 1));

    /// <summary>Applies one feedback report; true when <see cref="TargetBps"/> moved by 2% or more, or <see cref="FecPercent"/> changed.</summary>
    public bool OnFeedback(long nowMicros, long intervalMicros, ReadOnlySpan<StreamFeedback> streams)
    {
        var ceilingChanged = false;
        if (Interlocked.Exchange(ref _requestedMax, 0) is > 0 and var requested)
        {
            _maxBps = requested;
            _minBps = Math.Min(_floorBps, requested);
            _target = requested;
            _lossCeiling = requested;
            ceilingChanged = true;
        }

        long received = 0, lost = 0, queue = 0;
        foreach (var stream in streams)
        {
            received += stream.PacketsReceived;
            lost += stream.PacketsLost;
            queue = Math.Max(queue, stream.QueueDelayMicros);
        }

        if (received + lost > 0)
            Loss += LossSmoothing * (((double)lost / (received + lost)) - Loss);

        _queueIntervals = queue > QueueThresholdMicros ? _queueIntervals + 1 : 0;
        var heavyLoss = Loss > HeavyLoss;
        if (_queueIntervals >= 2 || heavyLoss)
        {
            if (nowMicros - _lastDecrease >= DecreaseSpacingMicros)
            {
                _lossCeiling = heavyLoss ? Math.Max(_minBps, _target * DecreaseFactor) : Math.Max(_lossCeiling, _target);
                _target = Math.Max(_minBps, _target * DecreaseFactor);
                _lastDecrease = nowMicros;
                Decreases++;
            }
        }
        else if (nowMicros - _lastDecrease >= HoldAfterDecreaseMicros && received > 0)
        {
            var limit = Loss <= ModerateLoss ? _maxBps : Math.Min(_maxBps, _lossCeiling);
            if (_target < limit)
                _target = Math.Min(limit, _target * (1 + (IncreasePerSecond * intervalMicros / 1_000_000.0)));
        }

        var fec = _fecFloor == 0 ? 0 : Math.Clamp(_fecFloor + (int)Math.Round(Loss * 300), _fecFloor, MaxFecPercent);
        var target = (long)_target;
        var changed = ceilingChanged || Math.Abs(target - TargetBps) >= TargetBps / 50 || (target != TargetBps && (target == _maxBps || target == _minBps)) || fec != FecPercent;
        if (changed)
        {
            TargetBps = target;
            FecPercent = fec;
        }

        return changed;
    }

    /// <summary>A stream's share of <paramref name="totalBps"/>, in proportion to its pixel rate.</summary>
    public static long Share(long totalBps, double pixelRate, double totalPixelRate) =>
        totalPixelRate <= 0 ? totalBps : (long)(totalBps * (pixelRate / totalPixelRate));
}
