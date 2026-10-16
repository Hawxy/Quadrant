using System.Runtime.CompilerServices;

namespace Quadrant.Core.Threading;

/// <summary>
/// Bounded lock-free single-producer/single-consumer ring for handing frames between dedicated threads.
/// Capacity is rounded up to a power of two. Each side caches the other side's index and only re-reads
/// it when the ring looks full (producer) or empty (consumer), so steady-state calls touch only their own cache line.
/// </summary>
public sealed class SpscRing<T>
{
    private readonly T[] _items;
    private readonly long _mask;
    private RingCursor _producer;
    private RingCursor _consumer;

    public SpscRing(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        var size = (int)BitOperations.RoundUpToPowerOf2((uint)capacity);
        _items = new T[size];
        _mask = size - 1;
    }

    public int Capacity => _items.Length;

    public int Count => (int)(Volatile.Read(ref _producer.Position) - Volatile.Read(ref _consumer.Position));

    /// <summary>Called by the producer thread only.</summary>
    public bool TryEnqueue(T item)
    {
        var tail = _producer.Position;
        if (tail - _producer.CachedOther >= _items.Length)
        {
            _producer.CachedOther = Volatile.Read(ref _consumer.Position);
            if (tail - _producer.CachedOther >= _items.Length)
                return false;
        }

        Slot(tail) = item;
        Volatile.Write(ref _producer.Position, tail + 1);
        return true;
    }

    /// <summary>Called by the consumer thread only.</summary>
    public bool TryDequeue(out T item)
    {
        var head = _consumer.Position;
        if (head == _consumer.CachedOther)
        {
            _consumer.CachedOther = Volatile.Read(ref _producer.Position);
            if (head == _consumer.CachedOther)
            {
                item = default!;
                return false;
            }
        }

        ref var slot = ref Slot(head);
        item = slot;
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            slot = default!;

        Volatile.Write(ref _consumer.Position, head + 1);
        return true;
    }

    // The mask keeps the index in range, so the bounds check can be skipped.
    private ref T Slot(long position) =>
        ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_items), (nint)(position & _mask));
}

/// <summary>One side's position plus its cached copy of the other side's, isolated on their own cache line.</summary>
[StructLayout(LayoutKind.Explicit, Size = 128)]
internal struct RingCursor
{
    [FieldOffset(64)]
    public long Position;

    [FieldOffset(72)]
    public long CachedOther;
}
