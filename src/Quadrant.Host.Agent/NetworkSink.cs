using Quadrant.Protocol;
using Quadrant.Transport.Media;

namespace Quadrant.Host.Agent;

/// <summary>Sends each encoded frame to the client, then records it in the stream's metrics; runs on the output thread.</summary>
internal sealed class NetworkSink(VideoPacketizer packetizer, StreamMonitor metrics) : IStreamSink
{
    public void OnFrame(in StreamFrame frame, ReadOnlySpan<byte> temporalUnit)
    {
        var info = new FrameInfo(frame.ReferenceFrame, WireClock.ToMicros(frame.PresentTimestamp), WireClock.ToMicros(frame.OutputTimestamp), frame.IsKeyFrame);
        packetizer.Send(frame.Index, info, temporalUnit);
        metrics.OnFrame(frame, temporalUnit);
    }
}
