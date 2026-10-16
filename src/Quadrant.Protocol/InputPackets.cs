using System.Buffers.Binary;

namespace Quadrant.Protocol;

public enum InputEventKind : byte
{
    /// <summary><see cref="InputEvent.Code"/> is a <see cref="InputPacket.KeyCode"/>.</summary>
    KeyDown = 1,
    KeyUp = 2,

    /// <summary><see cref="InputEvent.Code"/> is a <see cref="MouseButton"/>.</summary>
    ButtonDown = 3,
    ButtonUp = 4,

    /// <summary>X and Y are pixels in the stream's picture.</summary>
    MoveAbsolute = 5,

    /// <summary>X and Y are raw mouse counts.</summary>
    MoveRelative = 6,

    /// <summary>X is horizontal and Y vertical wheel movement, in units of 120 per notch.</summary>
    Wheel = 7,
}

public enum MouseButton : ushort
{
    Left = 0,
    Right = 1,
    Middle = 2,
    X1 = 3,
    X2 = 4,
}

/// <param name="Stream">The stream whose picture <see cref="InputEventKind.MoveAbsolute"/> coordinates refer to.</param>
public readonly record struct InputEvent(InputEventKind Kind, byte Stream, ushort Code, int X, int Y)
{
    public const int Length = 12;

    public void Write(Span<byte> destination)
    {
        destination[0] = (byte)Kind;
        destination[1] = Stream;
        BinaryPrimitives.WriteUInt16LittleEndian(destination[2..], Code);
        BinaryPrimitives.WriteInt32LittleEndian(destination[4..], X);
        BinaryPrimitives.WriteInt32LittleEndian(destination[8..], Y);
    }

    public static InputEvent Read(ReadOnlySpan<byte> source) => new(
        (InputEventKind)source[0],
        source[1],
        BinaryPrimitives.ReadUInt16LittleEndian(source[2..]),
        BinaryPrimitives.ReadInt32LittleEndian(source[4..]),
        BinaryPrimitives.ReadInt32LittleEndian(source[8..]));
}

/// <summary>
/// Body of a <see cref="PacketType.Input"/> datagram (client to host). Events are numbered from 1, and each datagram
/// carries the newest few, so one lost datagram loses nothing. It also carries the full key and button state after
/// its newest event: the host releases or presses whatever disagrees, so a longer loss cannot leave a key stuck.
/// Layout: newest event number (u32), event count (u8), pressed buttons (u8, bit per <see cref="MouseButton"/>),
/// two reserved bytes, a 512-bit key bitmap indexed by <see cref="KeyCode"/>, then the events, oldest first.
/// </summary>
public static class InputPacket
{
    public const int KeyStateLength = 64;
    public const int HeaderLength = 8 + KeyStateLength;
    public const int MaxEvents = 16;
    public const int MaxLength = HeaderLength + (MaxEvents * InputEvent.Length);

    /// <summary>A key as a set-1 scan code plus 0x100 for keys with the E0 prefix.</summary>
    public static ushort KeyCode(ushort scanCode, bool extended) => (ushort)((scanCode & 0xFF) | (extended ? 0x100 : 0));

    public static int Length(int events) => HeaderLength + (events * InputEvent.Length);

    public static void WriteHeader(Span<byte> body, uint newestEvent, int events, byte buttons, ReadOnlySpan<byte> keyState)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(body, newestEvent);
        body[4] = (byte)events;
        body[5] = buttons;
        body[6] = 0;
        body[7] = 0;
        keyState.CopyTo(body.Slice(8, KeyStateLength));
    }

    public static bool TryReadHeader(ReadOnlySpan<byte> body, out uint newestEvent, out int events, out byte buttons)
    {
        newestEvent = 0;
        events = 0;
        buttons = 0;
        if (body.Length < HeaderLength)
            return false;

        newestEvent = BinaryPrimitives.ReadUInt32LittleEndian(body);
        events = body[4];
        buttons = body[5];
        return events <= MaxEvents && body.Length >= Length(events) && events <= newestEvent;
    }

    public static ReadOnlySpan<byte> KeyState(ReadOnlySpan<byte> body) => body.Slice(8, KeyStateLength);

    public static InputEvent Event(ReadOnlySpan<byte> body, int index) => InputEvent.Read(body[(HeaderLength + (index * InputEvent.Length))..]);

    public static void WriteEvent(Span<byte> body, int index, in InputEvent e) => e.Write(body[(HeaderLength + (index * InputEvent.Length))..]);

    public static bool IsDown(ReadOnlySpan<byte> keyState, ushort keyCode) => (keyState[(keyCode >> 3) & 63] & (1 << (keyCode & 7))) != 0;

    public static void SetDown(Span<byte> keyState, ushort keyCode, bool down)
    {
        ref var b = ref keyState[(keyCode >> 3) & 63];
        b = down ? (byte)(b | (1 << (keyCode & 7))) : (byte)(b & ~(1 << (keyCode & 7)));
    }

    public static bool IsDown(byte buttons, MouseButton button) => (buttons & (1 << (int)button)) != 0;

    public static void SetDown(ref byte buttons, MouseButton button, bool down) =>
        buttons = down ? (byte)(buttons | (1 << (int)button)) : (byte)(buttons & ~(1 << (int)button));
}
