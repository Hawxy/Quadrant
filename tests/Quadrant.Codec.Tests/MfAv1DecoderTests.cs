using DirectN;
using DirectN.Extensions.Com;
using Quadrant.Codec.Av1;
using Quadrant.Gpu;
using Quadrant.Interop;

namespace Quadrant.Codec.Tests;

/// <summary>Decodes the D3D12 encoder's output; skips without an encoder or the AV1 Video Extension.</summary>
[NotInParallel]
public class MfAv1DecoderTests
{
    [Test]
    public async Task Every_frame_decodes_as_soon_as_it_is_submitted()
    {
        using var gpu = TestGpu.Open();
        var frames = gpu.EncodeAll(depth: 1, pipelined: false);
        using var device = D3D11Device.Create(gpu.Adapter);
        using var decoder = CreateDecoder(device);

        var lastTime = -1L;
        var meanError = 0.0;
        for (var i = 0; i < frames.Count; i++)
        {
            await Assert.That(decoder.Decode(frames[i], i, out var picture)).IsTrue().Because($"frame {i} produced no picture");
            lastTime = picture.Time;
            if (i == frames.Count - 1)
                meanError = MeanLumaError(device.Object, picture, i);
        }

        await Assert.That(lastTime).IsEqualTo(frames.Count - 1);
        await Assert.That(meanError).IsLessThan(4.0);
    }

    [Test]
    [Arguments(4, Av1RateControl.DriverCbr)]
    [Arguments(7, Av1RateControl.DriverCbr)]
    [Arguments(7, Av1RateControl.PerFrameQp)]
    public async Task A_recovery_from_an_older_frame_decodes_after_a_loss(int referenceFrames, Av1RateControl rateControl)
    {
        using var gpu = TestGpu.Open();
        using var encoder = gpu.CreateEncoder(depth: 1, referenceFrames, rateControl);
        using var device = D3D11Device.Create(gpu.Adapter);
        using var decoder = CreateDecoder(device);

        // Frames 20 and 21 never reach the decoder; frame 22 predicts from frame 19, the last one it decoded.
        // The decoder can return a picture one call late, so each picture is checked against the frame its time names.
        var worstError = 0.0;
        var lastTime = -1L;
        for (var i = 0; i < TestGpu.FrameCount; i++)
        {
            if (i == 22)
                await Assert.That(encoder.RecoverFrom(19)).IsTrue();

            var frame = encoder.Encode(gpu.Inputs[i], forceKeyFrame: i == 0);
            if (i == 22)
                await Assert.That(frame.ReferenceFrame).IsEqualTo(19);

            if (i is 20 or 21 || !decoder.Decode(encoder.EncodedData, i, out var picture) || picture.Time == lastTime)
                continue;

            lastTime = picture.Time;
            worstError = Math.Max(worstError, MeanLumaError(device.Object, picture, (int)picture.Time));
        }

        await Assert.That(lastTime).IsGreaterThan(TestGpu.FrameCount - 4);
        await Assert.That(worstError).IsLessThan(4.0);
    }

    [Test]
    [Arguments("0,1", Av1RateControl.DriverCbr)]
    [Arguments("0,10", Av1RateControl.DriverCbr)]
    [Arguments("0,10,11,12", Av1RateControl.DriverCbr)]
    [Arguments("0,10,11,12", Av1RateControl.PerFrameQp)]
    public async Task Inter_frames_after_any_key_frame_decode(string keyFrames, Av1RateControl rateControl)
    {
        var keys = keyFrames.Split(',').Select(int.Parse).ToHashSet();
        using var gpu = TestGpu.Open();
        using var encoder = gpu.CreateEncoder(depth: 1, rateControl: rateControl);
        using var device = D3D11Device.Create(gpu.Adapter);
        using var decoder = CreateDecoder(device);

        var worstError = 0.0;
        var lastTime = -1L;
        for (var i = 0; i < TestGpu.FrameCount; i++)
        {
            encoder.Encode(gpu.Inputs[i], forceKeyFrame: keys.Contains(i));
            if (!decoder.Decode(encoder.EncodedData, i, out var picture) || picture.Time == lastTime)
                continue;

            lastTime = picture.Time;
            worstError = Math.Max(worstError, MeanLumaError(device.Object, picture, (int)picture.Time));
        }

        await Assert.That(lastTime).IsGreaterThan(TestGpu.FrameCount - 4);
        await Assert.That(worstError).IsLessThan(4.0);
    }

    [Test]
    public async Task Steady_state_decoding_does_not_allocate()
    {
        using var gpu = TestGpu.Open();
        var frames = gpu.EncodeAll(depth: 1, pipelined: false);
        using var device = D3D11Device.Create(gpu.Adapter);
        using var decoder = CreateDecoder(device);
        for (var i = 0; i < 8; i++)
            decoder.Decode(frames[i], i, out _);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 8; i < frames.Count; i++)
            decoder.Decode(frames[i], i, out _);

        await Assert.That(GC.GetAllocatedBytesForCurrentThread() - before).IsEqualTo(0);
    }

    private static MfAv1Decoder CreateDecoder(IComObject<ID3D11Device> device)
    {
        Skip.Unless(MfAv1Decoder.IsAvailable(), "No AV1 decoder; install the AV1 Video Extension.");
        return new MfAv1Decoder(device.Object, TestGpu.Width, TestGpu.Height);
    }

    /// <summary>Mean absolute difference between the decoded luma plane and the encoder's input.</summary>
    private static unsafe double MeanLumaError(ID3D11Device device, DecodedPicture picture, int frame)
    {
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = TestGpu.Width,
            Height = TestGpu.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_NV12,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
        };
        nint stagingPtr;
        device.CreateTexture2D(desc, 0, (nint)(&stagingPtr)).ThrowOnError();
        using var staging = ComInterop.Wrap<ID3D11Texture2D>(stagingPtr);
        using var source = ComInterop.Borrow<ID3D11Texture2D>(picture.Texture);
        device.GetImmediateContext(out var contextObject);
        using var context = new ComObject<ID3D11DeviceContext>(contextObject);

        var box = new D3D11_BOX { right = TestGpu.Width, bottom = TestGpu.Height, back = 1 };
        context.Object.CopySubresourceRegion(staging.Object, 0, 0, 0, 0, source.Object, picture.Subresource, (nint)(&box));
        D3D11_MAPPED_SUBRESOURCE mapped;
        context.Object.Map(staging.Object, 0, D3D11_MAP.D3D11_MAP_READ, 0, (nint)(&mapped)).ThrowOnError();
        try
        {
            long total = 0;
            for (var y = 0; y < TestGpu.Height; y++)
            {
                var row = (byte*)mapped.pData + (y * mapped.RowPitch);
                for (var x = 0; x < TestGpu.Width; x++)
                    total += Math.Abs(row[x] - TestGpu.LumaAt(frame, x, y));
            }

            return (double)total / (TestGpu.Width * TestGpu.Height);
        }
        finally
        {
            context.Object.Unmap(staging.Object, 0);
        }
    }
}
