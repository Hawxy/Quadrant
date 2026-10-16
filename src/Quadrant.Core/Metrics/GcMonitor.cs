namespace Quadrant.Core.Metrics;

/// <summary>Tracks garbage collections since a baseline, used as a release gate for the hot path.</summary>
public sealed class GcMonitor
{
    private int _gen0;
    private int _gen1;
    private int _gen2;
    private long _allocatedBytes;

    public GcMonitor() => Reset();

    public int Gen0Collections => GC.CollectionCount(0) - _gen0;

    public int Gen1Collections => GC.CollectionCount(1) - _gen1;

    public int Gen2Collections => GC.CollectionCount(2) - _gen2;

    /// <summary>Bytes allocated by the calling thread since the baseline.</summary>
    public long ThreadAllocatedBytes => GC.GetAllocatedBytesForCurrentThread() - _allocatedBytes;

    public void Reset()
    {
        _gen0 = GC.CollectionCount(0);
        _gen1 = GC.CollectionCount(1);
        _gen2 = GC.CollectionCount(2);
        _allocatedBytes = GC.GetAllocatedBytesForCurrentThread();
    }
}
