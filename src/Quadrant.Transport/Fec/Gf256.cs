using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Quadrant.Transport.Fec;

/// <summary>
/// Arithmetic in GF(2^8) with the polynomial x^8 + x^4 + x^3 + x^2 + 1 (0x11D). Addition is XOR. Multiplying a whole
/// shard by a constant uses two 16-entry tables, one per nibble, looked up with byte shuffles (AVX2, SSSE3 or NEON).
/// </summary>
internal static class Gf256
{
    private static readonly byte[] Exp = new byte[512];
    private static readonly byte[] Log = new byte[256];
    private static readonly byte[] Products = new byte[256 * 256];
    private static readonly byte[] LowNibble = new byte[256 * 16];
    private static readonly byte[] HighNibble = new byte[256 * 16];

    static Gf256()
    {
        var x = 1;
        for (var i = 0; i < 255; i++)
        {
            Exp[i] = Exp[i + 255] = (byte)x;
            Log[x] = (byte)i;
            x <<= 1;
            if (x >= 256)
                x ^= 0x11D;
        }

        for (var a = 0; a < 256; a++)
        {
            for (var b = 0; b < 256; b++)
                Products[(a << 8) | b] = MultiplySlow((byte)a, (byte)b);

            for (var n = 0; n < 16; n++)
            {
                LowNibble[(a << 4) | n] = Products[(a << 8) | n];
                HighNibble[(a << 4) | n] = Products[(a << 8) | (n << 4)];
            }
        }
    }

    public static byte Multiply(byte a, byte b) => Products[(a << 8) | b];

    public static byte Inverse(byte a)
    {
        if (a == 0)
            throw new DivideByZeroException("Zero has no inverse in GF(256).");

        return Exp[255 - Log[a]];
    }

    private static byte MultiplySlow(byte a, byte b) => a == 0 || b == 0 ? (byte)0 : Exp[Log[a] + Log[b]];

    /// <summary>destination ^= coefficient · source, byte by byte.</summary>
    public static void MultiplyAdd(byte coefficient, ReadOnlySpan<byte> source, Span<byte> destination, bool vectorized = true)
    {
        if (coefficient == 0)
            return;

        var length = Math.Min(source.Length, destination.Length);
        ref var src = ref MemoryMarshal.GetReference(source);
        ref var dst = ref MemoryMarshal.GetReference(destination);
        var i = 0;
        if (vectorized)
        {
            if (coefficient == 1)
                i = Xor(ref src, ref dst, length);
            else if (Avx2.IsSupported)
                i = MultiplyAddAvx2(coefficient, ref src, ref dst, length);
            else if (Ssse3.IsSupported)
                i = MultiplyAddSsse3(coefficient, ref src, ref dst, length);
            else if (AdvSimd.Arm64.IsSupported)
                i = MultiplyAddNeon(coefficient, ref src, ref dst, length);
        }

        ref var row = ref Products[coefficient << 8];
        for (; i < length; i++)
            Unsafe.Add(ref dst, i) ^= Unsafe.Add(ref row, Unsafe.Add(ref src, i));
    }

    private static int Xor(ref byte src, ref byte dst, int length)
    {
        var i = 0;
        for (; i <= length - Vector256<byte>.Count; i += Vector256<byte>.Count)
            (Vector256.LoadUnsafe(ref dst, (nuint)i) ^ Vector256.LoadUnsafe(ref src, (nuint)i)).StoreUnsafe(ref dst, (nuint)i);

        for (; i <= length - Vector128<byte>.Count; i += Vector128<byte>.Count)
            (Vector128.LoadUnsafe(ref dst, (nuint)i) ^ Vector128.LoadUnsafe(ref src, (nuint)i)).StoreUnsafe(ref dst, (nuint)i);

        return i;
    }

    private static int MultiplyAddAvx2(byte coefficient, ref byte src, ref byte dst, int length)
    {
        var low128 = Vector128.LoadUnsafe(ref LowNibble[coefficient << 4]);
        var high128 = Vector128.LoadUnsafe(ref HighNibble[coefficient << 4]);
        var low = Vector256.Create(low128, low128);
        var high = Vector256.Create(high128, high128);
        var mask = Vector256.Create((byte)0x0F);
        var i = 0;
        for (; i <= length - Vector256<byte>.Count; i += Vector256<byte>.Count)
        {
            var s = Vector256.LoadUnsafe(ref src, (nuint)i);
            var product = Avx2.Shuffle(low, s & mask) ^ Avx2.Shuffle(high, Avx2.ShiftRightLogical(s.AsUInt16(), 4).AsByte() & mask);
            (Vector256.LoadUnsafe(ref dst, (nuint)i) ^ product).StoreUnsafe(ref dst, (nuint)i);
        }

        for (; i <= length - Vector128<byte>.Count; i += Vector128<byte>.Count)
        {
            var s = Vector128.LoadUnsafe(ref src, (nuint)i);
            var product = Ssse3.Shuffle(low128, s & Vector128.Create((byte)0x0F)) ^
                Ssse3.Shuffle(high128, Sse2.ShiftRightLogical(s.AsUInt16(), 4).AsByte() & Vector128.Create((byte)0x0F));
            (Vector128.LoadUnsafe(ref dst, (nuint)i) ^ product).StoreUnsafe(ref dst, (nuint)i);
        }

        return i;
    }

    private static int MultiplyAddSsse3(byte coefficient, ref byte src, ref byte dst, int length)
    {
        var low = Vector128.LoadUnsafe(ref LowNibble[coefficient << 4]);
        var high = Vector128.LoadUnsafe(ref HighNibble[coefficient << 4]);
        var mask = Vector128.Create((byte)0x0F);
        var i = 0;
        for (; i <= length - Vector128<byte>.Count; i += Vector128<byte>.Count)
        {
            var s = Vector128.LoadUnsafe(ref src, (nuint)i);
            var product = Ssse3.Shuffle(low, s & mask) ^ Ssse3.Shuffle(high, Sse2.ShiftRightLogical(s.AsUInt16(), 4).AsByte() & mask);
            (Vector128.LoadUnsafe(ref dst, (nuint)i) ^ product).StoreUnsafe(ref dst, (nuint)i);
        }

        return i;
    }

    private static int MultiplyAddNeon(byte coefficient, ref byte src, ref byte dst, int length)
    {
        var low = Vector128.LoadUnsafe(ref LowNibble[coefficient << 4]);
        var high = Vector128.LoadUnsafe(ref HighNibble[coefficient << 4]);
        var mask = Vector128.Create((byte)0x0F);
        var i = 0;
        for (; i <= length - Vector128<byte>.Count; i += Vector128<byte>.Count)
        {
            var s = Vector128.LoadUnsafe(ref src, (nuint)i);
            var product = AdvSimd.Arm64.VectorTableLookup(low, s & mask) ^ AdvSimd.Arm64.VectorTableLookup(high, AdvSimd.ShiftRightLogical(s, 4));
            (Vector128.LoadUnsafe(ref dst, (nuint)i) ^ product).StoreUnsafe(ref dst, (nuint)i);
        }

        return i;
    }
}
