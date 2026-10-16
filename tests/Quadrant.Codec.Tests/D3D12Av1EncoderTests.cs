using System.Diagnostics;
using DirectN;
using DirectN.Extensions.Com;
using Quadrant.Codec.Av1;
using Quadrant.Gpu;
using Quadrant.Interop;

namespace Quadrant.Codec.Tests;

/// <summary>Runs on the first hardware adapter and skips when it has no D3D12 AV1 encoder.</summary>
[NotInParallel]
public class D3D12Av1EncoderTests
{
    private const int FrameCount = TestGpu.FrameCount;

    [Test]
    [Arguments(3, 1)]
    [Arguments(3, 2)]
    [Arguments(4, 1)]
    public async Task Pipelined_encoding_writes_the_same_stream_as_synchronous_encoding(int depth, int keyFrames)
    {
        using var gpu = TestGpu.Open();
        var synchronous = gpu.EncodeAll(depth: 1, pipelined: false, keyFrames);
        var pipelined = gpu.EncodeAll(depth, pipelined: true, keyFrames);

        await Assert.That(pipelined.Count).IsEqualTo(FrameCount);
        for (var i = 0; i < FrameCount; i++)
            await Assert.That(pipelined[i].SequenceEqual(synchronous[i])).IsTrue().Because($"frame {i} differs");
    }

    [Test]
    public async Task Submitting_and_collecting_on_two_threads_writes_the_same_stream()
    {
        using var gpu = TestGpu.Open();
        var synchronous = gpu.EncodeAll(depth: 1, pipelined: false);

        using var encoder = gpu.CreateEncoder(depth: 2);
        using var free = new SemaphoreSlim(encoder.PipelineDepth);
        using var ready = new SemaphoreSlim(0);
        var submitter = new Thread(() =>
        {
            for (var i = 0; i < FrameCount; i++)
            {
                free.Wait();
                encoder.Submit(gpu.Inputs[i], forceKeyFrame: i == 0);
                ready.Release();
            }
        });
        submitter.Start();

        var collected = new List<byte[]>();
        for (var i = 0; i < FrameCount; i++)
        {
            ready.Wait();
            encoder.Collect();
            collected.Add(encoder.EncodedData.ToArray());
            free.Release();
        }

        submitter.Join();
        for (var i = 0; i < FrameCount; i++)
            await Assert.That(collected[i].SequenceEqual(synchronous[i])).IsTrue().Because($"frame {i} differs");
    }

    [Test]
    public async Task A_bitrate_set_before_the_first_frame_still_encodes_it()
    {
        using var gpu = TestGpu.Open();
        using var encoder = gpu.CreateEncoder(depth: 1);
        encoder.SetBitrate(12_000_000);

        var frame = encoder.Encode(gpu.Inputs[0], forceKeyFrame: true);
        await Assert.That(frame.IsKeyFrame).IsTrue();
        await Assert.That(frame.TileCount).IsEqualTo(1);

        encoder.SetBitrate(6_000_000);
        await Assert.That(encoder.Encode(gpu.Inputs[1]).TileCount).IsEqualTo(1);
    }

    [Test]
    public async Task Steady_state_encoding_does_not_allocate()
    {
        using var gpu = TestGpu.Open();
        using var encoder = gpu.CreateEncoder(depth: 2);

        // Warm up every call the loop makes, including a wait that hits its deadline.
        encoder.Submit(gpu.Inputs[0], forceKeyFrame: true);
        encoder.WaitForOutput(Stopwatch.GetTimestamp() + (Stopwatch.Frequency / 1000));
        encoder.Collect();

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 1; i < FrameCount; i++)
        {
            if (encoder.FramesInFlight == encoder.PipelineDepth)
                encoder.Collect();

            encoder.Submit(gpu.Inputs[i], forceKeyFrame: false);
        }

        while (encoder.FramesInFlight > 0)
            encoder.Collect();

        await Assert.That(GC.GetAllocatedBytesForCurrentThread() - before).IsEqualTo(0);
    }
}
