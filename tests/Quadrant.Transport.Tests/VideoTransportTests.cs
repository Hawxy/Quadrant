using System.Diagnostics;
using Quadrant.Protocol;
using Quadrant.Transport.Media;

namespace Quadrant.Transport.Tests;

public class VideoTransportTests
{
    private const int MaxDatagram = 1400;

    [Test]
    public async Task Delivers_frames_of_every_size_in_order()
    {
        int[] sizes = [0, 1, MaxDatagram - 64 - FrameInfo.Length, MaxDatagram, 5000, 300_000, 2_000_000];
        using var link = new Link(fecPercent: 10);
        for (var i = 0; i < sizes.Length; i++)
            link.Send(i, i - 1, Content(sizes[i], i));

        await Assert.That(link.Sink.Frames.Count).IsEqualTo(sizes.Length);
        for (var i = 0; i < sizes.Length; i++)
        {
            await Assert.That(link.Sink.Frames[i].Frame.Index).IsEqualTo(i);
            await Assert.That(link.Sink.Frames[i].Frame.Repaired).IsFalse();
            await Assert.That(link.Sink.Frames[i].Data.AsSpan().SequenceEqual(Content(sizes[i], i))).IsTrue();
        }

        await Assert.That(link.Sink.Requests.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Repairs_a_lost_shard_in_every_block()
    {
        using var link = new Link(fecPercent: 10) { Drop = header => header.Shard == 1 };
        for (var i = 0; i < 5; i++)
            link.Send(i, i - 1, Content(400_000, i));

        await Assert.That(link.Sink.Frames.Count).IsEqualTo(5);
        foreach (var (frame, data) in link.Sink.Frames)
        {
            await Assert.That(frame.Repaired).IsTrue();
            await Assert.That(data.AsSpan().SequenceEqual(Content(400_000, (int)frame.Index))).IsTrue();
        }

        await Assert.That(link.Receiver.Total.FramesRepaired).IsEqualTo(5);
    }

    [Test]
    public async Task A_lost_frame_requests_recovery_and_frames_predicting_from_it_are_discarded()
    {
        using var link = new Link(fecPercent: 10);
        for (var i = 0; i < 3; i++)
            link.Send(i, i - 1, Content(3000, i));

        link.Drop = _ => true;
        link.Send(3, 2, Content(3000, 3));
        link.Drop = null;
        link.Send(4, 3, Content(3000, 4));

        // The host answers the request by predicting frame 5 from the last good frame.
        link.Send(5, 2, Content(3000, 5));
        link.Send(6, 5, Content(3000, 6));

        var delivered = string.Join(',', link.Sink.Frames.Select(f => f.Frame.Index));
        await Assert.That(delivered).IsEqualTo("0,1,2,5,6");
        await Assert.That(link.Sink.Requests[0]).IsEqualTo(new RecoveryRequest(3, 2));
        await Assert.That(link.Receiver.Total.FramesLost).IsEqualTo(1);
        await Assert.That(link.Receiver.Total.FramesDiscarded).IsEqualTo(1);
        await Assert.That(link.Receiver.Total.Recoveries).IsEqualTo(1);
    }

    [Test]
    public async Task A_lost_last_frame_is_noticed_from_stream_status()
    {
        using var link = new Link(fecPercent: 0);
        link.Send(0, -1, Content(2000, 0));
        link.Drop = _ => true;
        link.Send(1, 0, Content(2000, 1));
        link.Receiver.OnStatus(new StreamStatus(1));

        link.Receiver.Poll(link.Clock + Ticks(5));
        await Assert.That(link.Sink.Requests.Count).IsEqualTo(0);

        link.Receiver.Poll(link.Clock + Ticks(11));
        await Assert.That(link.Sink.Requests.Count).IsEqualTo(1);
        await Assert.That(link.Sink.Requests[0]).IsEqualTo(new RecoveryRequest(1, 0));

        // Unanswered requests repeat after the retry interval.
        link.Receiver.Poll(link.Clock + Ticks(30));
        await Assert.That(link.Sink.Requests.Count).IsEqualTo(1);
        link.Receiver.Poll(link.Clock + Ticks(60));
        await Assert.That(link.Sink.Requests.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Clock_drift_over_an_idle_gap_is_not_reported_as_a_queue()
    {
        using var link = new Link(fecPercent: 10);
        for (var i = 0; i < 10; i++)
            link.Send(i, i - 1, Content(3000, i));

        // Two idle minutes, over which the client's clock gains 12 ms on the host's (100 ppm).
        link.Idle(Ticks(120_000));
        link.HostClockLagMicros = 12_000;
        for (var i = 10; i < 20; i++)
            link.Send(i, i - 1, Content(3000, i));

        link.Receiver.TakeFeedback();
        link.Send(20, 19, Content(3000, 20));
        await Assert.That(link.Receiver.TakeFeedback().QueueDelayMicros).IsLessThan(1000);
    }

    [Test]
    public async Task Sending_and_reassembling_does_not_allocate()
    {
        using var link = new Link(fecPercent: 10) { Drop = header => header.Frame % 7 == 0 && header.Shard == 2, Record = false };
        var payload = Content(20_000, 1);
        for (var i = 0; i < 200; i++)
            link.Send(i, i - 1, payload);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 200; i < 2200; i++)
            link.Send(i, i - 1, payload);

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        await Assert.That(allocated).IsEqualTo(0);
        await Assert.That(link.Sink.Delivered).IsEqualTo(2200);
        await Assert.That(link.Receiver.Total.FramesRepaired).IsGreaterThan(200);
    }

    private static long Ticks(double milliseconds) => (long)(milliseconds * Stopwatch.Frequency / 1000);

    private static byte[] Content(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    [Test]
    public async Task A_batch_arrives_as_separate_datagrams_in_order()
    {
        const int count = 30;
        const int last = 200;
        using var receiver = new MediaSocket();
        using var sender = new MediaSocket();
        var batch = new byte[(MaxDatagram * (count - 1)) + last];
        for (var i = 0; i < batch.Length; i++)
            batch[i] = (byte)(i / MaxDatagram);

        sender.SendSegmented(batch, MaxDatagram, MediaSocket.AddressOf(System.Net.IPAddress.Loopback, receiver.Port));

        var buffer = new byte[2048];
        var from = MediaSocket.NewAddress();
        for (var i = 0; i < count; i++)
        {
            var length = receiver.Receive(buffer, from, 1_000_000);
            await Assert.That(length).IsEqualTo(i < count - 1 ? MaxDatagram : last);
            await Assert.That(buffer.AsSpan(0, length).IndexOfAnyExcept((byte)i)).IsEqualTo(-1);
        }

        await Assert.That(receiver.Receive(buffer, from, 1000)).IsEqualTo(0);
        await Assert.That(sender.SegmentationOffload).IsTrue();
    }

    [Test]
    public async Task A_reused_stream_id_carries_on_its_datagram_numbers()
    {
        // The datagram header is the AES-GCM nonce, so a stream id that comes back must not start again at zero.
        using var socket = new MediaSocket();
        using var channel = new HostMediaChannel(socket, PacketCipher.NewKey(), PacketCipher.NewKey(), new NoEvents());
        ulong used;
        using (var first = channel.CreateStream(4, MaxDatagram, 10, 64 * 1024))
        {
            first.Send(0, new FrameInfo(-1, 0, 0), Content(20_000, 1));
            used = first.NextSequence;
        }

        using var second = channel.CreateStream(4, MaxDatagram, 10, 64 * 1024);
        using var other = channel.CreateStream(5, MaxDatagram, 10, 64 * 1024);

        await Assert.That(used).IsGreaterThan(0UL);
        await Assert.That(second.NextSequence).IsEqualTo(used);
        await Assert.That(other.NextSequence).IsEqualTo(0UL);
    }

    private sealed class NoEvents : IHostMediaEvents
    {
        public void OnClientAddress(System.Net.SocketAddress address)
        {
        }

        public void OnFeedback(long intervalMicros, ReadOnlySpan<StreamFeedback> streams)
        {
        }

        public void OnRecovery(byte stream, in RecoveryRequest request)
        {
        }

        public void OnInput(ReadOnlySpan<byte> body)
        {
        }
    }

    /// <summary>Packetizer and reassembler joined in memory, with a drop filter in between.</summary>
    private sealed class Link : IDatagramSender, IDisposable
    {
        private readonly PacketCipher _sendCipher;
        private readonly PacketCipher _receiveCipher;
        private readonly VideoPacketizer _packetizer;
        private readonly byte[] _buffer = new byte[MaxDatagram];

        public Link(int fecPercent)
        {
            var key = PacketCipher.NewKey();
            _sendCipher = new PacketCipher(key);
            _receiveCipher = new PacketCipher(key);
            _packetizer = new VideoPacketizer(4, _sendCipher, this, MaxDatagram, fecPercent);
            Receiver = new VideoReassembler(4, Sink, Sink);
        }

        public Collector Sink { get; } = new();

        public VideoReassembler Receiver { get; }

        public Func<VideoShardHeader, bool>? Drop { get; set; }

        public bool Record
        {
            set => Sink.Record = value;
        }

        public long Clock { get; private set; } = Stopwatch.GetTimestamp();

        /// <summary>How far the host's clock is behind the client's, which one-way delays include.</summary>
        public long HostClockLagMicros { get; set; }

        public void Idle(long ticks) => Clock += ticks;

        public void Send(long frame, long reference, byte[] temporalUnit)
        {
            Clock += Ticks(4);
            var host = WireClock.ToMicros(Clock) - HostClockLagMicros;
            _packetizer.Send(frame, new FrameInfo(reference, host, host), temporalUnit);
        }

        void IDatagramSender.Send(ReadOnlySpan<byte> datagram)
        {
            var header = VideoShardHeader.Read(datagram[MediaPacket.HeaderLength..]);
            if (Drop?.Invoke(header) == true)
                return;

            datagram.CopyTo(_buffer);
            var copy = _buffer.AsSpan(0, datagram.Length);
            MediaPacket.TryReadHeader(copy, out _, out _, out var sequence);
            var length = _receiveCipher.Open(copy, VideoShardHeader.PayloadOffset);
            Receiver.OnPacket(sequence, header, copy.Slice(VideoShardHeader.PayloadOffset, length), datagram.Length, Clock);
        }

        public void Dispose()
        {
            _packetizer.Dispose();
            _receiveCipher.Dispose();
        }
    }

    private sealed class Collector : IVideoFrameSink, IRecoveryRequester
    {
        public bool Record { get; set; } = true;

        public long Delivered { get; private set; }

        public List<(ReceivedFrame Frame, byte[] Data)> Frames { get; } = [];

        public List<RecoveryRequest> Requests { get; } = [];

        public void OnFrame(in ReceivedFrame frame, ReadOnlySpan<byte> temporalUnit)
        {
            Delivered++;
            if (Record)
                Frames.Add((frame, temporalUnit.ToArray()));
        }

        public void RequestRecovery(byte stream, in RecoveryRequest request) => Requests.Add(request);
    }
}
