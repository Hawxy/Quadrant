using System.Numerics;
using Quadrant.Transport.Fec;

namespace Quadrant.Transport.Tests;

public class ReedSolomonTests
{
    [Test]
    public async Task Every_nonzero_element_has_an_inverse()
    {
        for (var a = 1; a < 256; a++)
            await Assert.That(Gf256.Multiply((byte)a, Gf256.Inverse((byte)a))).IsEqualTo((byte)1);
    }

    [Test]
    [Arguments(1, 1, 1)]
    [Arguments(10, 2, 1357)]
    [Arguments(200, 55, 1400)]
    [Arguments(3, 3, 31)]
    [Arguments(7, 1, 64)]
    public async Task Vectorized_encoding_matches_scalar(int dataShards, int parityShards, int shardSize)
    {
        var data = RandomBytes(dataShards * shardSize, seed: dataShards);
        var vector = new byte[parityShards * shardSize];
        var scalar = new byte[parityShards * shardSize];

        ReedSolomon.Encode(data, dataShards, vector, parityShards, shardSize, vectorized: true);
        ReedSolomon.Encode(data, dataShards, scalar, parityShards, shardSize, vectorized: false);

        await Assert.That(vector.AsSpan().SequenceEqual(scalar)).IsTrue();
    }

    [Test]
    [Arguments(4, 3)]
    [Arguments(6, 2)]
    [Arguments(1, 4)]
    public async Task Rebuilds_every_erasure_pattern_within_the_parity_count(int dataShards, int parityShards)
    {
        const int shardSize = 37;
        var total = dataShards + parityShards;
        var original = RandomBytes(dataShards * shardSize, seed: 7);
        var parity = new byte[parityShards * shardSize];
        ReedSolomon.Encode(original, dataShards, parity, parityShards, shardSize);
        var decoder = new ReedSolomon();
        var failures = 0;
        for (var mask = 0; mask < 1 << total; mask++)
        {
            if (BitOperations.PopCount((uint)mask) > parityShards)
                continue;

            var received = new bool[total];
            var data = (byte[])original.Clone();
            var damaged = (byte[])parity.Clone();
            for (var i = 0; i < total; i++)
            {
                received[i] = (mask & (1 << i)) == 0;
                if (!received[i])
                    (i < dataShards ? data.AsSpan(i * shardSize, shardSize) : damaged.AsSpan((i - dataShards) * shardSize, shardSize)).Fill(0xEE);
            }

            if (!decoder.Reconstruct(data, damaged, dataShards, parityShards, shardSize, received) || !data.AsSpan().SequenceEqual(original))
                failures++;
        }

        await Assert.That(failures).IsEqualTo(0);
    }

    [Test]
    [Arguments(200, 55, true)]
    [Arguments(120, 12, true)]
    [Arguments(120, 12, false)]
    public async Task Rebuilds_random_erasures_in_large_blocks(int dataShards, int parityShards, bool vectorized)
    {
        const int shardSize = 1356;
        var random = new Random(dataShards);
        var original = RandomBytes(dataShards * shardSize, seed: 3);
        var parity = new byte[parityShards * shardSize];
        ReedSolomon.Encode(original, dataShards, parity, parityShards, shardSize);
        var decoder = new ReedSolomon();
        for (var trial = 0; trial < 20; trial++)
        {
            var received = new bool[dataShards + parityShards];
            Array.Fill(received, true);
            var data = (byte[])original.Clone();
            for (var lost = 0; lost < parityShards;)
            {
                var i = random.Next(received.Length);
                if (!received[i])
                    continue;

                received[i] = false;
                if (i < dataShards)
                    data.AsSpan(i * shardSize, shardSize).Clear();

                lost++;
            }

            await Assert.That(decoder.Reconstruct(data, parity, dataShards, parityShards, shardSize, received, vectorized)).IsTrue();
            await Assert.That(data.AsSpan().SequenceEqual(original)).IsTrue();
        }
    }

    [Test]
    public async Task Reports_failure_when_too_few_shards_arrived()
    {
        const int shardSize = 16;
        var data = RandomBytes(5 * shardSize, seed: 1);
        var parity = new byte[2 * shardSize];
        ReedSolomon.Encode(data, 5, parity, 2, shardSize);
        bool[] received = [false, true, false, true, false, true, true];

        await Assert.That(new ReedSolomon().Reconstruct(data, parity, 5, 2, shardSize, received)).IsFalse();
    }

    private static byte[] RandomBytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }
}
