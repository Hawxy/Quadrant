using DirectN;
using DirectN.Extensions.Com;
using Quadrant.Capture;
using Quadrant.Gpu;

namespace Quadrant.Host.Tests;

/// <summary>Streams the first monitor of the first adapter that has one; skips without an interactive desktop.</summary>
[NotInParallel]
public class StreamPipelineTests
{
    [Test]
    public async Task Streams_a_key_frame_first_and_stops_at_its_frame_limit()
    {
        var adapters = GpuAdapter.EnumerateHardware();
        try
        {
            var adapter = adapters.Find(a => DisplayOutputs.Enumerate(a).Count > 0);
            Skip.When(adapter is null, "No adapter has a monitor attached.");
            using var device = D3D12Device.Create(adapter!).Device;

            var sink = new RecordingSink();
            using var pipeline = new StreamPipeline(adapter!, device.Object, 0, new StreamSettings { BitrateBps = 10_000_000, MaxFrames = 1 }, sink);
            pipeline.Start();

            // The first acquire after opening the duplication always returns the current desktop image.
            await Assert.That(pipeline.WaitForExit(5000)).IsTrue();
            await Assert.That(pipeline.State).IsEqualTo(StreamState.Stopped);
            await Assert.That(sink.Frames.Count).IsEqualTo(1);
            await Assert.That(sink.Frames[0].IsKeyFrame).IsTrue();
            await Assert.That(sink.Frames[0].OutputTimestamp).IsGreaterThan(sink.Frames[0].PresentTimestamp);

            // A temporal unit starts with a temporal delimiter OBU, then a key frame's sequence header.
            await Assert.That(sink.FirstUnit[0]).IsEqualTo((byte)0x12);
            await Assert.That(sink.FirstUnit[2]).IsEqualTo((byte)0x0A);
        }
        finally
        {
            foreach (var a in adapters)
                a.Dispose();
        }
    }

    [Test]
    public async Task Stop_ends_a_running_stream_cleanly()
    {
        var adapters = GpuAdapter.EnumerateHardware();
        try
        {
            var adapter = adapters.Find(a => DisplayOutputs.Enumerate(a).Count > 0);
            Skip.When(adapter is null, "No adapter has a monitor attached.");
            using var device = D3D12Device.Create(adapter!).Device;

            var sink = new RecordingSink();
            using var pipeline = new StreamPipeline(adapter!, device.Object, 0, new StreamSettings { BitrateBps = 10_000_000 }, sink);
            pipeline.Start();
            Thread.Sleep(500);
            pipeline.Stop();

            await Assert.That(pipeline.State).IsEqualTo(StreamState.Stopped);
            await Assert.That(sink.Frames.Count).IsGreaterThanOrEqualTo(1);
            for (var i = 0; i < sink.Frames.Count; i++)
                await Assert.That(sink.Frames[i].Index).IsEqualTo(i);
        }
        finally
        {
            foreach (var a in adapters)
                a.Dispose();
        }
    }

    [Test]
    public async Task A_requested_key_frame_arrives_even_when_the_monitor_is_idle()
    {
        var adapters = GpuAdapter.EnumerateHardware();
        try
        {
            var adapter = adapters.Find(a => DisplayOutputs.Enumerate(a).Count > 0);
            Skip.When(adapter is null, "No adapter has a monitor attached.");
            using var device = D3D12Device.Create(adapter!).Device;

            var sink = new RecordingSink();
            using var pipeline = new StreamPipeline(adapter!, device.Object, 0, new StreamSettings { BitrateBps = 10_000_000 }, sink);
            pipeline.Start();
            Thread.Sleep(300);
            var before = sink.Count;
            pipeline.RequestKeyFrame();

            // On an idle monitor the previous image is encoded again; on a busy one the next capture carries the key frame.
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < deadline && !sink.HasKeyFrameAfter(before))
                Thread.Sleep(10);

            pipeline.Stop();
            await Assert.That(sink.HasKeyFrameAfter(before)).IsTrue();
            await Assert.That(pipeline.FramesSubmitted).IsEqualTo(sink.Frames.Count);
        }
        finally
        {
            foreach (var a in adapters)
                a.Dispose();
        }
    }

    private sealed class RecordingSink : IStreamSink
    {
        public List<StreamFrame> Frames { get; } = [];

        public byte[] FirstUnit { get; private set; } = [];

        public int Count
        {
            get
            {
                lock (Frames)
                    return Frames.Count;
            }
        }

        public bool HasKeyFrameAfter(int index)
        {
            lock (Frames)
                return Frames.Skip(Math.Max(index, 1)).Any(f => f.IsKeyFrame);
        }

        public void OnFrame(in StreamFrame frame, ReadOnlySpan<byte> temporalUnit)
        {
            lock (Frames)
            {
                if (Frames.Count == 0)
                    FirstUnit = temporalUnit.ToArray();

                Frames.Add(frame);
            }
        }
    }
}
