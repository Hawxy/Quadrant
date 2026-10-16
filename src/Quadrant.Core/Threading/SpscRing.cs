using System.Runtime.CompilerServices;

namespace Quadrant.Core.Threading;

/// <summary>
/// Bounded lock-free single-producer/single-consumer ring for handing frames between dedicated threads.
/// Capacity is rounded up to a power of two.
/// </summary>
public sealed class SpscRing<T>
{
    private readonly T[] _items;
    private readonly int _mask;
    private PaddedLong _head;
    private PaddedLong _tail;

    public SpscRing(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        var size = (int)BitOperations.RoundUpToPowerOf2((uint)capacity);
        _items = new T[size];
        _mask = size - 1;
    }

    public int Capacity => _items.Length;

    public int Count => (int)(Volatile.Read(ref _tail.Value) - Volatile.Read(ref _head.Value));

    /// <summary>Called by the producer thread only.</summary>
    public bool TryEnqueue(T item)
    {
        var tail = _tail.Value;
        if (tail - Volatile.Read(ref _head.Value) >= _items.Length)
            return false;

        _items[tail & _mask] = item;
        Volatile.Write(ref _tail.Value, tail + 1);
        return true;
    }

    /// <summary>Called by the consumer thread only.</summary>
    public bool TryDequeue(out T item)
    {
        var head = _head.Value;
        if (head == Volatile.Read(ref _tail.Value))
        {
            item = default!;
            return false;
        }

        var index = head & _mask;
        item = _items[index];
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            _items[index] = default!;

        Volatile.Write(ref _head.Value, head + 1);
        return true;
    }
}

/// <summary>A long isolated on its own cache line to avoid false sharing between producer and consumer.</summary>
[StructLayout(LayoutKind.Explicit, Size = 128)]
internal struct PaddedLong
{
    [FieldOffset(64)]
    public long Value;
}
