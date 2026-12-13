using Quadrant.Protocol;
using Quadrant.Transport.Media;

namespace Quadrant.Transport.Tests;

public class ProtocolTests
{
    [Test]
    public async Task Control_messages_round_trip()
    {
        ControlMessage[] messages =
        [
            new Hello(ControlMessage.ProtocolVersion, "client \u00e9", RequestPairing: true),
            new Welcome("host"),
            new PairingRequired(),
            new PairCommit([1, 2, 3]),
            new PairResult(true, "host"),
            new MonitorList([new MonitorInfo("0:1", @"\\.\DISPLAY2", 1440, 2560, 143_999, false), new MonitorInfo("0:0", @"\\.\DISPLAY3", 3440, 1440, 280_000, true)]),
            new StartStreams(["0:0", "0:1"], 60_000, 10, 1400, ShareClipboard: true),
            new SessionStarted(47601, new byte[32], Enumerable.Repeat((byte)7, 32).ToArray(), ShareClipboard: true),
            new StreamStarted(3, "0:0", 3440, 1440, 280, 280_000, 30_000),
            new StreamStarted(4, "0:0", 2560, 1440, 280, 280_000, 30_000, ReplacesStream: 3),
            new StreamEnded(3, "mode change", Replaced: true),
            new OpenStream("0:1", ReplacesStream: 4),
            new OpenStream("0:1", ReplacesStream: -1),
            new CloseStream(4),
            new SetBitrate(80_000),
            new SecureAttention(),
            new Notice("busy"),
            new Ping(123),
            new Pong(123, -456),
            new ErrorMessage("nope"),
            new CursorShape(5, 3, 4, 32, 32, new byte[CursorShape.MaskStride(32) * 32], new byte[32 * 32 * 4]),
            new CursorState(5, Visible: false),
            new MatchDisplays([new ClientDisplay("Ultrawide", 3440, 1440, 280_000, 0, 0, true), new ClientDisplay("Portrait", 1440, 2560, 143_910, 3440, -555, false)]),
            new DisplaysMatched([new DisplayMatch(0, "0:1", ""), new DisplayMatch(1, "", "No more displays")]),
        ];

        var writer = new ControlWriter();
        foreach (var message in messages)
        {
            writer.Clear();
            message.Write(writer);
            var read = ControlMessage.Read(writer.Written);
            writer.Clear();
            read.Write(writer);
            var again = writer.Written.ToArray();
            writer.Clear();
            message.Write(writer);

            await Assert.That(read.Type).IsEqualTo(message.Type);
            await Assert.That(again.AsSpan().SequenceEqual(writer.Written)).IsTrue();
        }

        var list = (MonitorList)ControlMessage.Read(Serialize(messages[5]));
        await Assert.That(list.Monitors[1]).IsEqualTo(((MonitorList)messages[5]).Monitors[1]);
        var match = (MatchDisplays)ControlMessage.Read(Serialize(messages[^2]));
        await Assert.That(match.Displays[1]).IsEqualTo(((MatchDisplays)messages[^2]).Displays[1]);
    }

    [Test]
    public async Task A_clipboard_round_trips_and_keeps_its_fingerprint()
    {
        var content = new ClipboardContent(
        [
            new ClipboardItem(ClipboardContent.Text, "copied \u00e9\0"u8.ToArray()),
            new ClipboardItem(ClipboardContent.Image, Enumerable.Range(0, 100_000).Select(i => (byte)i).ToArray()),
            new ClipboardItem(ClipboardContent.Html, []),
        ]);
        using var stream = new MemoryStream();
        await content.WriteAsync(stream, CancellationToken.None);
        stream.Position = 0;
        var read = await ClipboardContent.ReadAsync(stream, CancellationToken.None);

        await Assert.That(string.Join(",", read.Items.Select(i => i.Format))).IsEqualTo(string.Join(",", content.Items.Select(i => i.Format)));
        await Assert.That(read.Items[1].Data.AsSpan().SequenceEqual(content.Items[1].Data)).IsTrue();
        await Assert.That(read.Fingerprint().AsSpan().SequenceEqual(content.Fingerprint())).IsTrue();
        await Assert.That(new ClipboardContent([new ClipboardItem(ClipboardContent.Text, [1])]).Fingerprint().AsSpan().SequenceEqual(content.Fingerprint())).IsFalse();
    }

    [Test]
    public async Task A_clipboard_larger_than_allowed_is_refused()
    {
        using var stream = new MemoryStream();
        stream.WriteByte(1);
        stream.Write([4, 0, .."Text"u8]);
        stream.Write(BitConverter.GetBytes(ClipboardContent.MaxLength + 1));
        stream.Position = 0;
        await Assert.That(async () => await ClipboardContent.ReadAsync(stream, CancellationToken.None)).Throws<InvalidDataException>();

        stream.SetLength(0);
        stream.WriteByte((byte)(ClipboardContent.Formats.Count + 1));
        stream.Position = 0;
        await Assert.That(async () => await ClipboardContent.ReadAsync(stream, CancellationToken.None)).Throws<InvalidDataException>();
    }

    [Test]
    public async Task Input_packets_round_trip_with_key_state()
    {
        var keys = new byte[InputPacket.KeyStateLength];
        var extendedRight = InputPacket.KeyCode(0x4D, extended: true);
        InputPacket.SetDown(keys, extendedRight, true);
        InputPacket.SetDown(keys, 0x1E, true);
        InputPacket.SetDown(keys, 0x1E, false);
        var events = new[] { new InputEvent(InputEventKind.KeyDown, 0, extendedRight, 0, 0), new InputEvent(InputEventKind.MoveAbsolute, 2, 0, 1439, -5) };
        var body = new byte[InputPacket.Length(events.Length)];
        InputPacket.WriteHeader(body, 41, events.Length, 0b101, keys);
        for (var i = 0; i < events.Length; i++)
            InputPacket.WriteEvent(body, i, events[i]);

        await Assert.That(InputPacket.TryReadHeader(body, out var newest, out var count, out var buttons)).IsTrue();
        await Assert.That((newest, count, buttons)).IsEqualTo((41u, 2, (byte)0b101));
        await Assert.That(InputPacket.Event(body, 1)).IsEqualTo(events[1]);
        await Assert.That(InputPacket.IsDown(InputPacket.KeyState(body), extendedRight)).IsTrue();
        await Assert.That(InputPacket.IsDown(InputPacket.KeyState(body), 0x4D)).IsFalse();
        await Assert.That(InputPacket.IsDown(InputPacket.KeyState(body), 0x1E)).IsFalse();
        await Assert.That(InputPacket.TryReadHeader(body.AsSpan(0, body.Length - 1), out _, out _, out _)).IsFalse();
    }

    [Test]
    public async Task Truncated_control_messages_are_rejected()
    {
        var bytes = Serialize(new StreamStarted(3, "0:0", 3440, 1440, 280, 280_000, 30_000));

        await Assert.That(() => ControlMessage.Read(bytes.AsSpan(0, bytes.Length - 1))).Throws<InvalidDataException>();
    }

    [Test]
    public async Task Media_headers_round_trip()
    {
        var datagram = new byte[64];
        MediaPacket.WriteHeader(datagram, PacketType.Video, 9, 0x0102030405060708);
        var shard = new VideoShardHeader(1L << 40, 123_456, 300, 17, 200, 20);
        shard.Write(datagram.AsSpan(MediaPacket.HeaderLength));

        await Assert.That(MediaPacket.TryReadHeader(datagram, out var type, out var stream, out var sequence)).IsTrue();
        await Assert.That(type).IsEqualTo(PacketType.Video);
        await Assert.That(stream).IsEqualTo((byte)9);
        await Assert.That(sequence).IsEqualTo(0x0102030405060708UL);
        await Assert.That(VideoShardHeader.Read(datagram.AsSpan(MediaPacket.HeaderLength))).IsEqualTo(shard);

        var info = new FrameInfo(41, 1_000_000, 1_004_000);
        info.Write(datagram);
        await Assert.That(FrameInfo.Read(datagram)).IsEqualTo(info);
    }

    [Test]
    public async Task Sealed_datagrams_open_only_unaltered_and_with_the_same_key()
    {
        var key = PacketCipher.NewKey();
        using var sender = new PacketCipher(key);
        using var receiver = new PacketCipher(key);
        using var stranger = new PacketCipher(PacketCipher.NewKey());

        byte[] Sealed()
        {
            var datagram = new byte[MediaPacket.HeaderLength + 100 + MediaPacket.TagLength];
            MediaPacket.WriteHeader(datagram, PacketType.Feedback, 0, 5);
            for (var i = 0; i < 100; i++)
                datagram[MediaPacket.HeaderLength + i] = (byte)i;

            sender.Seal(datagram, MediaPacket.HeaderLength, 100);
            return datagram;
        }

        var good = Sealed();
        await Assert.That(good[MediaPacket.HeaderLength + 50]).IsNotEqualTo((byte)50);
        await Assert.That(receiver.Open(good, MediaPacket.HeaderLength)).IsEqualTo(100);
        await Assert.That(good[MediaPacket.HeaderLength + 50]).IsEqualTo((byte)50);

        var header = Sealed();
        header[5] ^= 1;
        await Assert.That(receiver.Open(header, MediaPacket.HeaderLength)).IsEqualTo(-1);

        var body = Sealed();
        body[MediaPacket.HeaderLength + 3] ^= 0x80;
        await Assert.That(receiver.Open(body, MediaPacket.HeaderLength)).IsEqualTo(-1);

        await Assert.That(stranger.Open(Sealed(), MediaPacket.HeaderLength)).IsEqualTo(-1);
    }

    private static byte[] Serialize(ControlMessage message)
    {
        var writer = new ControlWriter();
        message.Write(writer);
        return writer.Written.ToArray();
    }
}
