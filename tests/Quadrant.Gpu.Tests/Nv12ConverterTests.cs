using DirectN;
using DirectN.Extensions.Com;
using Quadrant.Interop;

namespace Quadrant.Gpu.Tests;

/// <summary>Runs on the first hardware adapter and skips when there is none.</summary>
[NotInParallel]
public class Nv12ConverterTests
{
    private const uint Width = 640;
    private const uint Height = 360;

    [Test]
    public async Task Matches_a_cpu_bt709_limited_range_conversion_within_one_code_value()
    {
        var bgra = new byte[Width * Height * 4];
        new Random(1234).NextBytes(bgra);

        // Flat patches: black, white and the primaries, each a 16x16 block.
        byte[][] colours = [[0, 0, 0], [255, 255, 255], [0, 0, 255], [0, 255, 0], [255, 0, 0]];
        for (var c = 0; c < colours.Length; c++)
        {
            for (var y = 0; y < 16; y++)
            {
                for (var x = 0; x < 16; x++)
                    colours[c].CopyTo(bgra.AsSpan((int)(((y * Width) + (c * 16) + x) * 4), 3));
            }
        }

        var nv12 = Convert(bgra);
        var expected = Reference(bgra);

        var worst = 0;
        for (var i = 0; i < nv12.Length; i++)
            worst = Math.Max(worst, Math.Abs(nv12[i] - expected[i]));

        await Assert.That(worst).IsLessThanOrEqualTo(1);
        await Assert.That(nv12[0]).IsEqualTo((byte)16);             // black luma
        await Assert.That(nv12[16]).IsEqualTo((byte)235);           // white luma
        var chroma = (int)(Width * Height);
        await Assert.That(nv12[chroma]).IsEqualTo((byte)128);       // black Cb
        await Assert.That(nv12[chroma + 1]).IsEqualTo((byte)128);   // black Cr
    }

    private static byte[] Convert(byte[] bgra)
    {
        var adapters = GpuAdapter.EnumerateHardware();
        try
        {
            Skip.When(adapters.Count == 0, "No hardware adapter.");
            using var device = D3D12Device.Create(adapters[0]).Device;
            Skip.Unless(Nv12Converter.IsSupported(device.Object), "The adapter cannot write NV12 from a compute shader.");

            using var source = D3D12Resources.CreateTexture2D(device.Object, Width, Height, DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM);
            using var target = Nv12Converter.CreateTarget(device.Object, Width, Height);
            var sourcePtr = ComInterop.InterfacePointer(source);
            var targetPtr = ComInterop.InterfacePointer(target);
            using var copier = new TextureCopier(device.Object);
            copier.Upload(sourcePtr, bgra);

            using var converter = new Nv12Converter(device.Object, Width, Height, [sourcePtr], [targetPtr]);
            converter.Queue.Wait(converter.Convert(0, 0));

            var nv12 = new byte[copier.SizeOf(targetPtr)];
            copier.Download(targetPtr, nv12);
            return nv12;
        }
        finally
        {
            foreach (var adapter in adapters)
                adapter.Dispose();
        }
    }

    private static byte[] Reference(byte[] bgra)
    {
        var nv12 = new byte[Width * Height * 3 / 2];
        var chroma = (int)(Width * Height);
        for (var y = 0; y < Height; y += 2)
        {
            for (var x = 0; x < Width; x += 2)
            {
                double r = 0, g = 0, b = 0;
                for (var i = 0; i < 4; i++)
                {
                    var px = x + (i & 1);
                    var py = y + (i >> 1);
                    var o = (int)(((py * Width) + px) * 4);
                    double pb = bgra[o] / 255.0, pg = bgra[o + 1] / 255.0, pr = bgra[o + 2] / 255.0;
                    nv12[(py * Width) + px] = Code(16 + (219 * ((0.2126 * pr) + (0.7152 * pg) + (0.0722 * pb))));
                    r += pr / 4;
                    g += pg / 4;
                    b += pb / 4;
                }

                var c = chroma + (int)((y / 2 * Width) + x);
                nv12[c] = Code(128 + (224 * ((-0.114572 * r) - (0.385428 * g) + (0.5 * b))));
                nv12[c + 1] = Code(128 + (224 * ((0.5 * r) - (0.454153 * g) - (0.045847 * b))));
            }
        }

        return nv12;
    }

    private static byte Code(double value) => (byte)Math.Clamp(Math.Round(value), 0, 255);
}
