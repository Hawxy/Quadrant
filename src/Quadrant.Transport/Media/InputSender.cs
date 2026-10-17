using System.Diagnostics;
using System.Net;
using Quadrant.Protocol;

namespace Quadrant.Transport.Media;

/// <summary>
/// The client's keyboard and mouse, sent as <see cref="PacketType.Input"/> datagrams. Every datagram repeats the
/// newest <see cref="InputPacket.MaxEvents"/> events and the full key and button state, and the latest one is sent
/// again shortly after each change and then periodically, so a lost datagram costs at most a delay. Mouse moves
/// that arrive faster than one datagram a millisecond are merged. Any thread may call; calls are serialized.
/// </summary>
public sealed class InputSender : IDisposable
{
    private static readonly long MoveInterval = Stopwatch.Frequency / 1000;
    private static readonly long RepeatAfterChange = Stopwatch.Frequency / 100;
    private static readonly long RepeatWhileHeld = Stopwatch.Frequency / 20;
    private static readonly long RepeatIdle = Stopwatch.Frequency / 2;

    private readonly Lock _lock = new();
    private readonly MediaSocket _socket;
    private SocketAddress _host;
    private PacketCipher _cipher;
    private readonly InputEvent[] _events = new InputEvent[InputPacket.MaxEvents];
    private readonly byte[] _keys = new byte[InputPacket.KeyStateLength];
    private readonly byte[] _datagram = new byte[MediaPacket.HeaderLength + InputPacket.MaxLength + MediaPacket.TagLength];
    private uint _newest;
    private uint _sentThrough;
    private byte _buttons;
    private ulong _sequence;
    private long _lastSend;
    private long _lastChange;
    private InputEvent _scratch;

    internal InputSender(MediaSocket socket, SocketAddress host, byte[] clientToHostKey)
    {
        _socket = socket;
        _host = host;
        _cipher = new PacketCipher(clientToHostKey);
    }

    /// <summary>A key by <see cref="InputPacket.KeyCode"/>; a repeated key down is auto-repeat. The release of a key the host never saw pressed is dropped.</summary>
    public void Key(ushort keyCode, bool down)
    {
        lock (_lock)
        {
            if (!down && !InputPacket.IsDown(_keys, keyCode))
                return;

            InputPacket.SetDown(_keys, keyCode, down);
            Add(new InputEvent(down ? InputEventKind.KeyDown : InputEventKind.KeyUp, 0, keyCode, 0, 0));
            Send(Stopwatch.GetTimestamp());
        }
    }

    /// <summary>A press of a held button, or the release of one not held, is dropped.</summary>
    public void Button(MouseButton button, bool down)
    {
        lock (_lock)
        {
            if (InputPacket.IsDown(_buttons, button) == down)
                return;

            InputPacket.SetDown(ref _buttons, button, down);
            Add(new InputEvent(down ? InputEventKind.ButtonDown : InputEventKind.ButtonUp, 0, (ushort)button, 0, 0));
            Send(Stopwatch.GetTimestamp());
        }
    }

    /// <summary>Moves the host's cursor to a pixel of a stream's picture.</summary>
    public void MoveAbsolute(byte stream, int x, int y)
    {
        lock (_lock)
        {
            ref var pending = ref Pending();
            if (pending.Kind == InputEventKind.MoveAbsolute && pending.Stream == stream)
                pending = pending with { X = x, Y = y };
            else
                Add(new InputEvent(InputEventKind.MoveAbsolute, stream, 0, x, y));

            SendMove();
        }
    }

    /// <summary>Moves the host's mouse by raw counts, as games read it.</summary>
    public void MoveRelative(int dx, int dy)
    {
        lock (_lock)
        {
            ref var pending = ref Pending();
            if (pending.Kind == InputEventKind.MoveRelative)
                pending = pending with { X = pending.X + dx, Y = pending.Y + dy };
            else
                Add(new InputEvent(InputEventKind.MoveRelative, 0, 0, dx, dy));

            SendMove();
        }
    }

    /// <summary>Wheel movement in units of 120 per notch.</summary>
    public void Wheel(int horizontal, int vertical)
    {
        lock (_lock)
        {
            Add(new InputEvent(InputEventKind.Wheel, 0, 0, horizontal, vertical));
            Send(Stopwatch.GetTimestamp());
        }
    }

    /// <summary>Releases every held key and button, as when the stream window loses focus.</summary>
    public void ReleaseAll()
    {
        lock (_lock)
        {
            if (_buttons == 0 && !_keys.AsSpan().ContainsAnyExcept((byte)0))
                return;

            Array.Clear(_keys);
            _buttons = 0;
            _lastChange = Stopwatch.GetTimestamp();
            Send(_lastChange);
        }
    }

    /// <summary>Sends merged moves and repeats the latest state; the media channel calls it every millisecond or so.</summary>
    internal void Tick(long now)
    {
        lock (_lock)
        {
            if (_newest == 0)
                return;

            if (_sentThrough != _newest)
            {
                if (now - _lastSend >= MoveInterval)
                    Send(now);

                return;
            }

            var held = _buttons != 0 || _keys.AsSpan().ContainsAnyExcept((byte)0);
            var interval = now - _lastChange < 2 * RepeatAfterChange ? RepeatAfterChange : held ? RepeatWhileHeld : RepeatIdle;
            if (now - _lastSend >= interval)
                Send(now);
        }
    }

    /// <summary>The newest event if it has not been sent yet, so a move can merge into it; otherwise a default event.</summary>
    private ref InputEvent Pending()
    {
        if (_newest > _sentThrough)
            return ref _events[(_newest - 1) % InputPacket.MaxEvents];

        _scratch = default;
        return ref _scratch;
    }

    private void Add(in InputEvent e)
    {
        _newest++;
        _events[(_newest - 1) % InputPacket.MaxEvents] = e;
        _lastChange = Stopwatch.GetTimestamp();
    }

    private void SendMove()
    {
        var now = Stopwatch.GetTimestamp();
        if (now - _lastSend >= MoveInterval)
            Send(now);
    }

    private void Send(long now)
    {
        var count = (int)Math.Min(_newest, InputPacket.MaxEvents);
        var datagram = _datagram.AsSpan();
        var body = datagram[MediaPacket.HeaderLength..];
        InputPacket.WriteHeader(body, _newest, count, _buttons, _keys);
        for (var i = 0; i < count; i++)
            InputPacket.WriteEvent(body, i, _events[(_newest - (uint)count + (uint)i) % InputPacket.MaxEvents]);

        MediaPacket.WriteHeader(datagram, PacketType.Input, 0, _sequence++);
        _socket.Send(datagram[.._cipher.Seal(datagram, MediaPacket.HeaderLength, InputPacket.Length(count))], _host);
        _sentThrough = _newest;
        _lastSend = now;
    }

    /// <summary>
    /// Sends to a new session of the host from now on. Events are numbered from the start again, so the new session
    /// does not replay the old one's; keys and buttons held now are not pressed there, and their release is dropped.
    /// </summary>
    internal void Retarget(SocketAddress host, byte[] clientToHostKey)
    {
        lock (_lock)
        {
            _host = host;
            _cipher.Dispose();
            _cipher = new PacketCipher(clientToHostKey);
            _newest = _sentThrough = 0;
            Array.Clear(_events);
            Array.Clear(_keys);
            _buttons = 0;
        }
    }

    public void Dispose()
    {
        lock (_lock)
            _cipher.Dispose();
    }
}
