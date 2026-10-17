using System.Diagnostics;

namespace Quadrant.Codec.Av1;

/// <summary>
/// Picks each frame's AV1 quantizer index from the sizes of recent frames, for drivers whose own rate control ignores
/// bitrate changes and size limits. A leaky bucket drains at the target bitrate (at least one frame budget per frame,
/// so an unpaced stream is judged per frame); each frame aims for its budget less a share of what the bucket holds.
/// The quantizer moves by how far the last frame missed its aim, scaled by how many steps halve the frame size, which
/// is learnt from consecutive frames because it varies widely with content. It rises at once and falls by a limited
/// amount per frame time, so quality returns gradually during motion but at once after a pause. Key frames keep their
/// own quantizer and aim for several frame budgets. Submit and collect may call from different threads.
/// </summary>
internal sealed class Av1QpController
{
    /// <summary>Low enough that typed text stays sharp; small changes then cost a few KiB a frame.</summary>
    public const uint MinQp = 16;
    public const uint MaxQp = 255;

    private const double InitialStepsPerHalving = 48;
    private const double MinStepsPerHalving = 8;
    private const double MaxStepsPerHalving = 96;

    /// <summary>Share of each measured slope taken into the estimate.</summary>
    private const double SlopeRate = 0.3;

    /// <summary>Share of the miss corrected by one frame, which damps the swing from frames already in flight.</summary>
    private const double Damping = 0.7;

    private const double MaxRise = 64;

    /// <summary>The largest drop in quantizer per frame time.</summary>
    private const double MaxFall = 16;

    /// <summary>Frames over which the bucket is emptied.</summary>
    private const double DrainFrames = 4;

    /// <summary>The smallest aim, as a share of the frame budget, however full the bucket is.</summary>
    private const double MinAim = 0.1;

    /// <summary>Frames smaller than this share of the budget say little about the slope.</summary>
    private const double MinSlopeSample = 0.05;

    private const double KeyFrameBudgets = 6;
    private const uint InitialQp = 96;

    private readonly Lock _lock = new();
    private readonly double _frameRate;
    private double _bitrate;
    private double _bucketBits;
    private double _stepsPerHalving = InitialStepsPerHalving;
    private double _interQp = InitialQp;
    private double _keyQp = InitialQp;
    private uint _lastQp;
    private double _lastBits;
    private long _lastTicks = -1;

    public Av1QpController(long bitrateBps, double frameRate)
    {
        _frameRate = frameRate;
        _bitrate = bitrateBps;
    }

    public void SetBitrate(long bitrateBps)
    {
        lock (_lock)
            _bitrate = bitrateBps;
    }

    public uint Next(bool keyFrame)
    {
        lock (_lock)
            return (uint)Math.Round(keyFrame ? _keyQp : _interQp);
    }

    /// <param name="submittedTicks">The frame's <see cref="Stopwatch"/> submission timestamp.</param>
    public void Observe(int bytes, bool keyFrame, uint qp, long submittedTicks)
    {
        lock (_lock)
        {
            var budget = _bitrate / _frameRate;
            var frameTimes = _lastTicks < 0 ? 1 : Math.Max(1, (double)(submittedTicks - _lastTicks) / Stopwatch.Frequency * _frameRate);
            _lastTicks = submittedTicks;

            var bits = Math.Max(bytes, 1) * 8.0;
            _bucketBits = Math.Max(0, _bucketBits + bits - (budget * frameTimes));

            var aim = keyFrame ? budget * KeyFrameBudgets : Math.Max(budget * MinAim, budget - (_bucketBits / DrainFrames));
            if (!keyFrame)
                LearnSlope(qp, bits, budget);

            var step = Damping * _stepsPerHalving * Math.Log2(bits / aim);
            step = Math.Clamp(step, -MaxFall * frameTimes, MaxRise);
            var next = Math.Clamp(qp + step, MinQp, MaxQp);
            if (keyFrame)
            {
                _keyQp = next;
                return;
            }

            _interQp = next;
            _lastQp = qp;
            _lastBits = bits;
        }
    }

    /// <summary>Takes the slope between this frame and the last when their quantizers differ and both say something.</summary>
    private void LearnSlope(uint qp, double bits, double budget)
    {
        if (_lastBits <= 0 || qp == _lastQp || bits < budget * MinSlopeSample || _lastBits < budget * MinSlopeSample)
            return;

        var halvings = Math.Log2(_lastBits / bits);
        var steps = (double)qp - _lastQp;
        if (halvings * steps <= 0)
            return;

        var measured = Math.Clamp(steps / halvings, MinStepsPerHalving, MaxStepsPerHalving);
        _stepsPerHalving += SlopeRate * (measured - _stepsPerHalving);
    }
}
