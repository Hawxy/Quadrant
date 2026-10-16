namespace Quadrant.Transport.Fec;

/// <summary>
/// Systematic Reed-Solomon erasure code over GF(2^8) with a Cauchy parity matrix: parity shard <c>j</c> is
/// Σ<sub>i</sub> 1 / ((k + j) ⊕ i) · data<sub>i</sub>. Every square submatrix of a Cauchy matrix is invertible, so any
/// <c>k</c> of the <c>k + m</c> shards rebuild the data. At most 255 shards per block. Shards are laid out back to back
/// in one span each for data and parity. An instance holds the decoder's scratch; it is not thread-safe.
/// </summary>
public sealed class ReedSolomon
{
    public const int MaxShards = 255;

    private byte[] _matrix = new byte[64];
    private byte[] _syndromes = [];
    private readonly int[] _missing = new int[MaxShards];
    private readonly int[] _parityRows = new int[MaxShards];

    private static byte Coefficient(int parityShard, int dataShard, int dataShards) =>
        Gf256.Inverse((byte)((dataShards + parityShard) ^ dataShard));

    public static void Encode(ReadOnlySpan<byte> data, int dataShards, Span<byte> parity, int parityShards, int shardSize) =>
        Encode(data, dataShards, parity, parityShards, shardSize, vectorized: true);

    internal static void Encode(ReadOnlySpan<byte> data, int dataShards, Span<byte> parity, int parityShards, int shardSize, bool vectorized)
    {
        Validate(dataShards, parityShards);
        parity[..(parityShards * shardSize)].Clear();
        for (var i = 0; i < dataShards; i++)
        {
            var shard = data.Slice(i * shardSize, shardSize);
            for (var j = 0; j < parityShards; j++)
                Gf256.MultiplyAdd(Coefficient(j, i, dataShards), shard, parity.Slice(j * shardSize, shardSize), vectorized);
        }
    }

    /// <summary>
    /// Rebuilds the data shards that did not arrive, in place in <paramref name="data"/>. <paramref name="received"/>
    /// has one entry per shard, data first. Returns false when fewer than <paramref name="dataShards"/> shards arrived.
    /// </summary>
    public bool Reconstruct(Span<byte> data, ReadOnlySpan<byte> parity, int dataShards, int parityShards, int shardSize, ReadOnlySpan<bool> received) =>
        Reconstruct(data, parity, dataShards, parityShards, shardSize, received, vectorized: true);

    internal bool Reconstruct(Span<byte> data, ReadOnlySpan<byte> parity, int dataShards, int parityShards, int shardSize, ReadOnlySpan<bool> received, bool vectorized)
    {
        Validate(dataShards, parityShards);
        var missing = 0;
        for (var i = 0; i < dataShards; i++)
        {
            if (!received[i])
                _missing[missing++] = i;
        }

        if (missing == 0)
            return true;

        var rows = 0;
        for (var j = 0; j < parityShards && rows < missing; j++)
        {
            if (received[dataShards + j])
                _parityRows[rows++] = j;
        }

        if (rows < missing)
            return false;

        // Each chosen parity shard minus the contribution of the data that arrived leaves a combination of the missing shards.
        if (_syndromes.Length < missing * shardSize)
            _syndromes = new byte[missing * shardSize];

        var syndromes = _syndromes.AsSpan(0, missing * shardSize);
        for (var r = 0; r < missing; r++)
        {
            var syndrome = syndromes.Slice(r * shardSize, shardSize);
            parity.Slice(_parityRows[r] * shardSize, shardSize).CopyTo(syndrome);
            for (var i = 0; i < dataShards; i++)
            {
                if (received[i])
                    Gf256.MultiplyAdd(Coefficient(_parityRows[r], i, dataShards), data.Slice(i * shardSize, shardSize), syndrome, vectorized);
            }
        }

        var inverse = Invert(missing, dataShards);
        for (var c = 0; c < missing; c++)
        {
            var shard = data.Slice(_missing[c] * shardSize, shardSize);
            shard.Clear();
            for (var r = 0; r < missing; r++)
                Gf256.MultiplyAdd(inverse[(c * missing) + r], syndromes.Slice(r * shardSize, shardSize), shard, vectorized);
        }

        return true;
    }

    /// <summary>Inverts the Cauchy submatrix [chosen parity rows × missing data columns] by Gauss-Jordan elimination.</summary>
    private ReadOnlySpan<byte> Invert(int n, int dataShards)
    {
        if (_matrix.Length < 2 * n * n)
            _matrix = new byte[2 * n * n];

        var a = _matrix.AsSpan(0, n * n);
        var inverse = _matrix.AsSpan(n * n, n * n);
        inverse.Clear();
        for (var r = 0; r < n; r++)
        {
            for (var c = 0; c < n; c++)
                a[(r * n) + c] = Coefficient(_parityRows[r], _missing[c], dataShards);

            inverse[(r * n) + r] = 1;
        }

        for (var col = 0; col < n; col++)
        {
            var pivot = col;
            while (a[(pivot * n) + col] == 0)
                pivot++;

            if (pivot != col)
            {
                SwapRows(a, n, pivot, col);
                SwapRows(inverse, n, pivot, col);
            }

            var scale = Gf256.Inverse(a[(col * n) + col]);
            ScaleRow(a, n, col, scale);
            ScaleRow(inverse, n, col, scale);
            for (var r = 0; r < n; r++)
            {
                var factor = a[(r * n) + col];
                if (r == col || factor == 0)
                    continue;

                for (var c = 0; c < n; c++)
                {
                    a[(r * n) + c] ^= Gf256.Multiply(factor, a[(col * n) + c]);
                    inverse[(r * n) + c] ^= Gf256.Multiply(factor, inverse[(col * n) + c]);
                }
            }
        }

        return inverse;
    }

    private static void SwapRows(Span<byte> m, int n, int a, int b)
    {
        for (var c = 0; c < n; c++)
            (m[(a * n) + c], m[(b * n) + c]) = (m[(b * n) + c], m[(a * n) + c]);
    }

    private static void ScaleRow(Span<byte> m, int n, int row, byte scale)
    {
        for (var c = 0; c < n; c++)
            m[(row * n) + c] = Gf256.Multiply(scale, m[(row * n) + c]);
    }

    private static void Validate(int dataShards, int parityShards)
    {
        if (dataShards < 1 || parityShards < 0 || dataShards + parityShards > MaxShards)
            throw new ArgumentOutOfRangeException(nameof(dataShards), $"{dataShards} data and {parityShards} parity shards do not fit one block of {MaxShards}.");
    }
}
