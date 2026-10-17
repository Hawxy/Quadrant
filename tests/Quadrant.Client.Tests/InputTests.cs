using System.Net;
using Quadrant.Input;
using Quadrant.Protocol;
using Quadrant.Transport.Media;
using Windows.Win32.UI.Input.KeyboardAndMouse;

namespace Quadrant.Client.Tests;

public class InputTests
{
    private const ushort KeyA = 0x1E;
    private const ushort KeyB = 0x30;

    [Test]
    public async Task Events_repeated_in_later_datagrams_are_applied_once()
    {
        var host = new Host();
        var client = new PacketBuilder();
        host.Injector.Apply(client.Key(KeyA, down: true));
        host.Injector.Apply(client.Key(KeyB, down: true));

        // The second datagram repeats the first key down; only B is new.
        await Assert.That(host.Keys()).IsEqualTo("down 1E, down 30");
    }

    [Test]
    public async Task A_lost_key_up_is_repaired_by_the_next_datagram()
    {
        var host = new Host();
        var client = new PacketBuilder();
        host.Injector.Apply(client.Key(KeyA, down: true));
        client.Key(KeyA, down: false);
        for (var i = 0; i < InputPacket.MaxEvents; i++)
            client.Move(1, 1);

        // The key up fell out of the event window, but the key state still says A is up.
        host.Injector.Apply(client.Move(1, 1));

        await Assert.That(host.Keys()).IsEqualTo("down 1E, up 1E");
    }

    [Test]
    public async Task A_release_of_something_not_held_is_not_injected()
    {
        var host = new Host();
        var client = new PacketBuilder();
        host.Injector.Apply(client.Key(KeyA, down: false));
        host.Injector.Apply(client.Button(MouseButton.Right, down: false));

        await Assert.That(host.Inputs.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Ending_the_session_releases_held_keys_and_buttons()
    {
        var host = new Host();
        var client = new PacketBuilder();
        host.Injector.Apply(client.Key(KeyA, down: true));
        host.Injector.Apply(client.Button(MouseButton.Left, down: true));
        host.Inputs.Clear();

        host.Injector.ReleaseAll();

        await Assert.That(host.Keys()).IsEqualTo("up 1E");
        await Assert.That(host.Inputs.Count(i => i.type == INPUT_TYPE.INPUT_MOUSE && i.Anonymous.mi.dwFlags == MOUSE_EVENT_FLAGS.MOUSEEVENTF_LEFTUP)).IsEqualTo(1);
    }

    [Test]
    public async Task Absolute_moves_map_through_the_stream_layout()
    {
        var host = new Host();
        var client = new PacketBuilder();
        host.Injector.Apply(client.Absolute(stream: 3, x: 10, y: 20));
        host.Injector.Apply(client.Absolute(stream: 9, x: 10, y: 20));

        // Stream 9 is unknown to the layout, so only the first move is injected.
        var moves = host.Inputs.Where(i => i.type == INPUT_TYPE.INPUT_MOUSE).ToList();
        await Assert.That(moves.Count).IsEqualTo(1);
        await Assert.That(moves[0].Anonymous.mi.dwFlags.HasFlag(MOUSE_EVENT_FLAGS.MOUSEEVENTF_ABSOLUTE | MOUSE_EVENT_FLAGS.MOUSEEVENTF_VIRTUALDESK)).IsTrue();
        await Assert.That(string.Join("; ", host.Layout.Mapped)).IsEqualTo("(3, 10, 20)");
    }

    [Test]
    public async Task The_sender_reaches_the_injector_and_merges_quick_moves()
    {
        using var receiver = new MediaSocket();
        using var socket = new MediaSocket();
        var key = PacketCipher.NewKey();
        using var cipher = new PacketCipher(key);
        using var sender = new InputSender(socket, MediaSocket.AddressOf(IPAddress.Loopback, receiver.Port), key);
        var host = new Host();

        sender.Key(KeyA, down: true);
        sender.MoveRelative(3, 4);
        sender.MoveRelative(5, 6);
        sender.Key(KeyA, down: false);

        var buffer = new byte[2048];
        var from = MediaSocket.NewAddress();
        int length;
        while ((length = receiver.Receive(buffer, from, 200_000)) > 0)
            Deliver(buffer.AsSpan(0, length), cipher, host);

        await Assert.That(host.Keys()).IsEqualTo("down 1E, up 1E");
        var relative = host.Inputs.Where(i => i.type == INPUT_TYPE.INPUT_MOUSE && i.Anonymous.mi.dwFlags == MOUSE_EVENT_FLAGS.MOUSEEVENTF_MOVE).ToList();
        await Assert.That(relative.Sum(i => i.Anonymous.mi.dx)).IsEqualTo(8);
        await Assert.That(relative.Sum(i => i.Anonymous.mi.dy)).IsEqualTo(10);
    }

    [Test]
    public async Task After_a_reconnect_the_new_session_gets_only_new_input()
    {
        using var oldHost = new MediaSocket();
        using var newHost = new MediaSocket();
        using var socket = new MediaSocket();
        var oldKey = PacketCipher.NewKey();
        var newKey = PacketCipher.NewKey();
        using var cipher = new PacketCipher(newKey);
        using var sender = new InputSender(socket, MediaSocket.AddressOf(IPAddress.Loopback, oldHost.Port), oldKey);
        var host = new Host();

        sender.Key(KeyA, down: true);
        sender.Key(KeyA, down: false);
        sender.Button(MouseButton.Left, down: true);
        sender.Retarget(MediaSocket.AddressOf(IPAddress.Loopback, newHost.Port), newKey);
        sender.Key(KeyB, down: true);
        sender.Button(MouseButton.Left, down: false);

        var buffer = new byte[2048];
        var from = MediaSocket.NewAddress();
        int length;
        while ((length = newHost.Receive(buffer, from, 200_000)) > 0)
            Deliver(buffer.AsSpan(0, length), cipher, host);

        // The old session's key presses are not replayed, and the button held across the reconnect is neither pressed nor released.
        await Assert.That(host.Keys()).IsEqualTo("down 30");
        await Assert.That(host.Inputs.Count(i => i.type == INPUT_TYPE.INPUT_MOUSE)).IsEqualTo(0);
    }

    private static void Deliver(Span<byte> datagram, PacketCipher cipher, Host host)
    {
        if (MediaPacket.TryReadHeader(datagram, out var type, out _, out _) && type == PacketType.Input)
            host.Injector.Apply(datagram.Slice(MediaPacket.HeaderLength, cipher.Open(datagram, MediaPacket.HeaderLength)));
    }

    private sealed class Host : IInputSink
    {
        public Host() => Injector = new InputInjector(Layout, this);

        public FakeLayout Layout { get; } = new();

        public InputInjector Injector { get; }

        public List<INPUT> Inputs { get; } = [];

        public void Send(ReadOnlySpan<INPUT> inputs) => Inputs.AddRange(inputs.ToArray());

        public string Keys() => string.Join(", ", Inputs
            .Where(i => i.type == INPUT_TYPE.INPUT_KEYBOARD)
            .Select(i => $"{((i.Anonymous.ki.dwFlags & KEYBD_EVENT_FLAGS.KEYEVENTF_KEYUP) != 0 ? "up" : "down")} {i.Anonymous.ki.wScan:X2}"));
    }

    private sealed class FakeLayout : IInputLayout
    {
        public List<(int Stream, int X, int Y)> Mapped { get; } = [];

        public bool TryMap(byte stream, int x, int y, out int desktopX, out int desktopY)
        {
            desktopX = x;
            desktopY = y;
            if (stream != 3)
                return false;

            Mapped.Add((stream, x, y));
            return true;
        }
    }

    /// <summary>Builds input datagram bodies the way the client's sender does, without merging or timing.</summary>
    private sealed class PacketBuilder
    {
        private readonly List<InputEvent> _events = [];
        private readonly byte[] _keys = new byte[InputPacket.KeyStateLength];
        private byte _buttons;

        public byte[] Key(ushort code, bool down)
        {
            InputPacket.SetDown(_keys, code, down);
            return Add(new InputEvent(down ? InputEventKind.KeyDown : InputEventKind.KeyUp, 0, code, 0, 0));
        }

        public byte[] Button(MouseButton button, bool down)
        {
            InputPacket.SetDown(ref _buttons, button, down);
            return Add(new InputEvent(down ? InputEventKind.ButtonDown : InputEventKind.ButtonUp, 0, (ushort)button, 0, 0));
        }

        public byte[] Move(int dx, int dy) => Add(new InputEvent(InputEventKind.MoveRelative, 0, 0, dx, dy));

        public byte[] Absolute(byte stream, int x, int y) => Add(new InputEvent(InputEventKind.MoveAbsolute, stream, 0, x, y));

        private byte[] Add(InputEvent e)
        {
            _events.Add(e);
            var count = Math.Min(_events.Count, InputPacket.MaxEvents);
            var body = new byte[InputPacket.Length(count)];
            InputPacket.WriteHeader(body, (uint)_events.Count, count, _buttons, _keys);
            for (var i = 0; i < count; i++)
                InputPacket.WriteEvent(body, i, _events[_events.Count - count + i]);

            return body;
        }
    }
}
