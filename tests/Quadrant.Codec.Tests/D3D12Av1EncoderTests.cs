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
    private const uint Width = 1280;
    private const uint Height = 720;
    private const int FrameCount = 48;

    [Test]
    public async Task Pipelined_encoding_writes_the_same_stream_as_synchronous_encoding()
    {
        using var gpu = TestGpu.Open();
        var synchronous = gpu.EncodeAll(depth: 1, pipelined: false);
        var pipelined = gpu.EncodeAll(depth: 3, pipelined: true);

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

    private sealed class TestGpu : IDisposable
    {
        private readonly List<GpuAdapter> _adapters;
        private readonly IComObject<ID3D12Device> _device;
        private readonly IComObject<ID3D12Resource>[] _textures = new IComObject<ID3D12Resource>[FrameCount];

        private TestGpu(List<GpuAdapter> adapters, IComObject<ID3D12Device> device)
        {
            _adapters = adapters;
            _device = device;
            using var uploader = new Nv12Uploader(device.Object, Width, Height);
            var luma = new byte[Width * Height];
            var chroma = new byte[Width * Height / 2];
            for (var i = 0; i < FrameCount; i++)
            {
                // A diagonal gradient that moves 4 pixels a frame, with a flat chroma plane.
                for (var y = 0; y < Height; y++)
                {
                    for (var x = 0; x < Width; x++)
                        luma[(y * Width) + x] = (byte)(x + y + (4 * i));
                }

                chroma.AsSpan().Fill(128);
                _textures[i] = uploader.CreateTexture(luma, chroma);
                Inputs[i] = ComInterop.InterfacePointer(_textures[i]);
            }
        }

        public nint[] Inputs { get; } = new nint[FrameCount];

        public static TestGpu Open()
        {
            var adapters = GpuAdapter.EnumerateHardware();
            Skip.When(adapters.Count == 0, "No hardware adapter.");
            var device = D3D12Device.Create(adapters[0]).Device;
            var gpu = new TestGpu(adapters, device);
            try
            {
                gpu.CreateEncoder(depth: 1).Dispose();
            }
            catch (NotSupportedException e)
            {
                gpu.Dispose();
                Skip.Test($"No D3D12 AV1 encoder: {e.Message}");
            }

            return gpu;
        }

        public D3D12Av1Encoder CreateEncoder(int depth) => new(_device.Object, new Av1EncoderOptions
        {
            Width = Width,
            Height = Height,
            BitrateBps = 8_000_000,
            PipelineDepth = depth,
        });

        /// <summary>Encodes every input, either one at a time or keeping the pipeline full.</summary>
        public List<byte[]> EncodeAll(int depth, bool pipelined)
        {
            using var encoder = CreateEncoder(depth);
            var output = new List<byte[]>();
            for (var i = 0; i < FrameCount; i++)
            {
                if (!pipelined)
                {
                    encoder.Encode(Inputs[i], forceKeyFrame: i == 0);
                    output.Add(encoder.EncodedData.ToArray());
                    continue;
                }

                if (encoder.FramesInFlight == encoder.PipelineDepth)
                {
                    encoder.Collect();
                    output.Add(encoder.EncodedData.ToArray());
                }

                encoder.Submit(Inputs[i], forceKeyFrame: i == 0);
            }

            while (encoder.FramesInFlight > 0)
            {
                encoder.Collect();
                output.Add(encoder.EncodedData.ToArray());
            }

            return output;
        }

        public void Dispose()
        {
            foreach (var texture in _textures)
                texture?.Dispose();

            _device.Dispose();
            foreach (var adapter in _adapters)
                adapter.Dispose();
        }
    }
}
