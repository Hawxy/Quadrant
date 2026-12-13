namespace Quadrant.Protocol;

public enum ControlType : ushort
{
    Hello = 1,
    Welcome = 2,
    PairingRequired = 3,
    PairCommit = 4,
    PairReveal = 5,
    PairResult = 6,
    MonitorList = 10,
    StartStreams = 11,
    SessionStarted = 12,
    StreamStarted = 13,
    StreamEnded = 14,
    OpenStream = 15,
    CloseStream = 16,
    SetBitrate = 17,
    SecureAttention = 18,
    Ping = 20,
    Pong = 21,
    Error = 30,
    Notice = 31,
    CursorShape = 40,
    CursorState = 41,
    MatchDisplays = 50,
    DisplaysMatched = 51,
}

/// <summary>
/// A message on the QUIC control stream. On the wire each is a 32-bit length, a 16-bit <see cref="ControlType"/>
/// and the fields in declaration order.
/// </summary>
public abstract record ControlMessage
{
    public const ushort ProtocolVersion = 5;

    /// <summary>Upper bound on one message, so a peer cannot make the other side buffer without limit.</summary>
    public const int MaxLength = 64 * 1024;

    public abstract ControlType Type { get; }

    protected abstract void WriteFields(ControlWriter writer);

    public void Write(ControlWriter writer)
    {
        writer.WriteUInt16((ushort)Type);
        WriteFields(writer);
    }

    public static ControlMessage Read(ReadOnlySpan<byte> source)
    {
        var reader = new ControlReader(source);
        var type = (ControlType)reader.ReadUInt16();
        return type switch
        {
            ControlType.Hello => new Hello(reader.ReadUInt16(), reader.ReadString(), reader.ReadBool()),
            ControlType.Welcome => new Welcome(reader.ReadString()),
            ControlType.PairingRequired => new PairingRequired(),
            ControlType.PairCommit => new PairCommit(reader.ReadBytes()),
            ControlType.PairReveal => new PairReveal(reader.ReadBytes()),
            ControlType.PairResult => new PairResult(reader.ReadBool(), reader.ReadString()),
            ControlType.MonitorList => MonitorList.ReadFields(ref reader),
            ControlType.StartStreams => StartStreams.ReadFields(ref reader),
            ControlType.SessionStarted => new SessionStarted(reader.ReadUInt16(), reader.ReadBytes(), reader.ReadBytes(), reader.ReadBool()),
            ControlType.StreamStarted => new StreamStarted(
                reader.ReadByte(), reader.ReadString(), reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32(), (short)reader.ReadUInt16()),
            ControlType.StreamEnded => new StreamEnded(reader.ReadByte(), reader.ReadString(), reader.ReadBool()),
            ControlType.OpenStream => new OpenStream(reader.ReadString(), (short)reader.ReadUInt16()),
            ControlType.CloseStream => new CloseStream(reader.ReadByte()),
            ControlType.SetBitrate => new SetBitrate(reader.ReadUInt32()),
            ControlType.SecureAttention => new SecureAttention(),
            ControlType.Ping => new Ping(reader.ReadInt64()),
            ControlType.Pong => new Pong(reader.ReadInt64(), reader.ReadInt64()),
            ControlType.Error => new ErrorMessage(reader.ReadString()),
            ControlType.Notice => new Notice(reader.ReadString()),
            ControlType.CursorShape => new CursorShape(
                reader.ReadUInt32(), reader.ReadUInt16(), reader.ReadUInt16(), reader.ReadUInt16(), reader.ReadUInt16(), reader.ReadBytes(), reader.ReadBytes()),
            ControlType.CursorState => new CursorState(reader.ReadUInt32(), reader.ReadBool()),
            ControlType.MatchDisplays => MatchDisplays.ReadFields(ref reader),
            ControlType.DisplaysMatched => DisplaysMatched.ReadFields(ref reader),
            _ => throw new InvalidDataException($"Unknown control message type {(ushort)type}."),
        };
    }
}

/// <summary>Client to host, first message on a connection.</summary>
/// <param name="RequestPairing">The client does not know the host's certificate, so it needs PIN pairing even if the host trusts the client.</param>
public sealed record Hello(ushort Version, string ClientName, bool RequestPairing) : ControlMessage
{
    public override ControlType Type => ControlType.Hello;

    protected override void WriteFields(ControlWriter writer)
    {
        writer.WriteUInt16(Version);
        writer.WriteString(ClientName);
        writer.WriteBool(RequestPairing);
    }
}

/// <summary>Host to client: the client's certificate is trusted.</summary>
public sealed record Welcome(string HostName) : ControlMessage
{
    public override ControlType Type => ControlType.Welcome;

    protected override void WriteFields(ControlWriter writer) => writer.WriteString(HostName);
}

/// <summary>Host to client: the client is not paired; PIN pairing follows.</summary>
public sealed record PairingRequired : ControlMessage
{
    public override ControlType Type => ControlType.PairingRequired;

    protected override void WriteFields(ControlWriter writer)
    {
    }
}

/// <summary>A commitment to one PIN bit in a pairing round.</summary>
public sealed record PairCommit(byte[] Commitment) : ControlMessage
{
    public override ControlType Type => ControlType.PairCommit;

    protected override void WriteFields(ControlWriter writer) => writer.WriteBytes(Commitment);
}

/// <summary>Opens the sender's commitment of the current pairing round.</summary>
public sealed record PairReveal(byte[] Nonce) : ControlMessage
{
    public override ControlType Type => ControlType.PairReveal;

    protected override void WriteFields(ControlWriter writer) => writer.WriteBytes(Nonce);
}

/// <summary>Host to client: the outcome of pairing.</summary>
public sealed record PairResult(bool Paired, string HostName) : ControlMessage
{
    public override ControlType Type => ControlType.PairResult;

    protected override void WriteFields(ControlWriter writer)
    {
        writer.WriteBool(Paired);
        writer.WriteString(HostName);
    }
}

/// <param name="Id">Stable within a host run: "adapter:output".</param>
public sealed record MonitorInfo(string Id, string Name, uint Width, uint Height, uint RefreshMilliHertz, bool IsPrimary)
{
    /// <summary>The device name without its \\.\ prefix, such as DISPLAY1.</summary>
    public string DisplayName => Name.TrimStart('\\', '.');

    /// <summary>Size and refresh rate, such as "3440×1440, 280 Hz".</summary>
    public string Mode => $"{Width}×{Height}, {RefreshMilliHertz / 1000.0:F0} Hz";
}

/// <summary>Host to client after authentication: the monitors the client can stream. Sent again when they change during a session.</summary>
public sealed record MonitorList(IReadOnlyList<MonitorInfo> Monitors) : ControlMessage
{
    public override ControlType Type => ControlType.MonitorList;

    protected override void WriteFields(ControlWriter writer)
    {
        writer.WriteByte(checked((byte)Monitors.Count));
        foreach (var monitor in Monitors)
        {
            writer.WriteString(monitor.Id);
            writer.WriteString(monitor.Name);
            writer.WriteUInt32(monitor.Width);
            writer.WriteUInt32(monitor.Height);
            writer.WriteUInt32(monitor.RefreshMilliHertz);
            writer.WriteBool(monitor.IsPrimary);
        }
    }

    internal static MonitorList ReadFields(ref ControlReader reader)
    {
        var monitors = new MonitorInfo[reader.ReadByte()];
        for (var i = 0; i < monitors.Length; i++)
            monitors[i] = new MonitorInfo(reader.ReadString(), reader.ReadString(), reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadBool());

        return new MonitorList(monitors);
    }
}

/// <summary>Client to host: stream these monitors.</summary>
/// <param name="MaxBitrateKbps">Ceiling for the sum of all streams; the bitrate controller stays at or below it.</param>
/// <param name="FecPercent">Parity shards as a percentage of data shards, at least one per block; 0 disables FEC.</param>
/// <param name="MaxDatagram">Largest UDP payload the host may send.</param>
/// <param name="ShareClipboard">The client shares its clipboard with the host and takes the host's.</param>
public sealed record StartStreams(IReadOnlyList<string> MonitorIds, uint MaxBitrateKbps, byte FecPercent, ushort MaxDatagram, bool ShareClipboard) : ControlMessage
{
    public override ControlType Type => ControlType.StartStreams;

    protected override void WriteFields(ControlWriter writer)
    {
        writer.WriteByte(checked((byte)MonitorIds.Count));
        foreach (var id in MonitorIds)
            writer.WriteString(id);

        writer.WriteUInt32(MaxBitrateKbps);
        writer.WriteByte(FecPercent);
        writer.WriteUInt16(MaxDatagram);
        writer.WriteBool(ShareClipboard);
    }

    internal static StartStreams ReadFields(ref ControlReader reader)
    {
        var ids = new string[reader.ReadByte()];
        for (var i = 0; i < ids.Length; i++)
            ids[i] = reader.ReadString();

        return new StartStreams(ids, reader.ReadUInt32(), reader.ReadByte(), reader.ReadUInt16(), reader.ReadBool());
    }
}

/// <summary>One of the client's monitors, as its desktop shows it: a portrait monitor is taller than wide.</summary>
/// <param name="Left">Position in the client's desktop coordinates, so the host can arrange its displays the same way.</param>
public sealed record ClientDisplay(string Name, uint Width, uint Height, uint RefreshMilliHertz, int Left, int Top, bool IsPrimary);

/// <summary>
/// Client to host, after the first <see cref="MonitorList"/> and before <see cref="StartStreams"/>: give the host's
/// managed displays (dummy plugs) these monitors' modes and arrangement. The host answers with a new
/// <see cref="MonitorList"/>, then <see cref="DisplaysMatched"/>.
/// </summary>
public sealed record MatchDisplays(IReadOnlyList<ClientDisplay> Displays) : ControlMessage
{
    public override ControlType Type => ControlType.MatchDisplays;

    protected override void WriteFields(ControlWriter writer)
    {
        writer.WriteByte(checked((byte)Displays.Count));
        foreach (var display in Displays)
        {
            writer.WriteString(display.Name);
            writer.WriteUInt32(display.Width);
            writer.WriteUInt32(display.Height);
            writer.WriteUInt32(display.RefreshMilliHertz);
            writer.WriteUInt32(unchecked((uint)display.Left));
            writer.WriteUInt32(unchecked((uint)display.Top));
            writer.WriteBool(display.IsPrimary);
        }
    }

    internal static MatchDisplays ReadFields(ref ControlReader reader)
    {
        var displays = new ClientDisplay[reader.ReadByte()];
        for (var i = 0; i < displays.Length; i++)
        {
            displays[i] = new ClientDisplay(
                reader.ReadString(), reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32(), unchecked((int)reader.ReadUInt32()), unchecked((int)reader.ReadUInt32()), reader.ReadBool());
        }

        return new MatchDisplays(displays);
    }
}

/// <summary>Which host monitor now mirrors a client monitor.</summary>
/// <param name="ClientIndex">The client monitor's place in <see cref="MatchDisplays.Displays"/>.</param>
/// <param name="MonitorId">The host monitor, as the latest <see cref="MonitorList"/> names it; empty when there is none.</param>
/// <param name="Reason">Why there is none, or empty.</param>
public sealed record DisplayMatch(byte ClientIndex, string MonitorId, string Reason);

/// <summary>Host to client: the outcome of <see cref="MatchDisplays"/>.</summary>
public sealed record DisplaysMatched(IReadOnlyList<DisplayMatch> Matches) : ControlMessage
{
    public override ControlType Type => ControlType.DisplaysMatched;

    protected override void WriteFields(ControlWriter writer)
    {
        writer.WriteByte(checked((byte)Matches.Count));
        foreach (var match in Matches)
        {
            writer.WriteByte(match.ClientIndex);
            writer.WriteString(match.MonitorId);
            writer.WriteString(match.Reason);
        }
    }

    internal static DisplaysMatched ReadFields(ref ControlReader reader)
    {
        var matches = new DisplayMatch[reader.ReadByte()];
        for (var i = 0; i < matches.Length; i++)
            matches[i] = new DisplayMatch(reader.ReadByte(), reader.ReadString(), reader.ReadString());

        return new DisplaysMatched(matches);
    }
}

/// <summary>Host to client: where to send media datagrams and the session's AES-256-GCM keys, one per direction.</summary>
/// <param name="ShareClipboard">Both ends share their clipboards, each sending its own over a unidirectional QUIC stream (<see cref="ClipboardContent"/>).</param>
public sealed record SessionStarted(ushort MediaPort, byte[] HostToClientKey, byte[] ClientToHostKey, bool ShareClipboard) : ControlMessage
{
    public override ControlType Type => ControlType.SessionStarted;

    protected override void WriteFields(ControlWriter writer)
    {
        writer.WriteUInt16(MediaPort);
        writer.WriteBytes(HostToClientKey);
        writer.WriteBytes(ClientToHostKey);
        writer.WriteBool(ShareClipboard);
    }
}

/// <summary>Host to client: a stream started. A stream id is reused only after the other 255 have been used.</summary>
/// <param name="ReplacesStream">The stream this one takes the place of (after a mode change or a switch of monitor), or -1.</param>
public sealed record StreamStarted(byte StreamId, string MonitorId, uint Width, uint Height, uint FrameRate, uint RefreshMilliHertz, uint BitrateKbps, short ReplacesStream = -1)
    : ControlMessage
{
    public override ControlType Type => ControlType.StreamStarted;

    protected override void WriteFields(ControlWriter writer)
    {
        writer.WriteByte(StreamId);
        writer.WriteString(MonitorId);
        writer.WriteUInt32(Width);
        writer.WriteUInt32(Height);
        writer.WriteUInt32(FrameRate);
        writer.WriteUInt32(RefreshMilliHertz);
        writer.WriteUInt32(BitrateKbps);
        writer.WriteUInt16(unchecked((ushort)ReplacesStream));
    }
}

/// <summary>Host to client: a stream ended.</summary>
/// <param name="Replaced">A <see cref="StreamStarted"/> that replaces this stream follows, so its window should stay.</param>
public sealed record StreamEnded(byte StreamId, string Reason, bool Replaced = false) : ControlMessage
{
    public override ControlType Type => ControlType.StreamEnded;

    protected override void WriteFields(ControlWriter writer)
    {
        writer.WriteByte(StreamId);
        writer.WriteString(Reason);
        writer.WriteBool(Replaced);
    }
}

/// <summary>Client to host, during a session: stream another monitor, optionally in place of a running stream.</summary>
/// <param name="ReplacesStream">The stream to end once the new one runs, or -1 to add a stream.</param>
public sealed record OpenStream(string MonitorId, short ReplacesStream) : ControlMessage
{
    public override ControlType Type => ControlType.OpenStream;

    protected override void WriteFields(ControlWriter writer)
    {
        writer.WriteString(MonitorId);
        writer.WriteUInt16(unchecked((ushort)ReplacesStream));
    }
}

/// <summary>Client to host: stop one stream; the session goes on.</summary>
public sealed record CloseStream(byte StreamId) : ControlMessage
{
    public override ControlType Type => ControlType.CloseStream;

    protected override void WriteFields(ControlWriter writer) => writer.WriteByte(StreamId);
}

/// <summary>Client to host: a new ceiling for all streams together, in kbit/s.</summary>
public sealed record SetBitrate(uint MaxBitrateKbps) : ControlMessage
{
    public override ControlType Type => ControlType.SetBitrate;

    protected override void WriteFields(ControlWriter writer) => writer.WriteUInt32(MaxBitrateKbps);
}

/// <summary>Client to host: press Ctrl+Alt+Del on the host, which only Windows itself can do.</summary>
public sealed record SecureAttention : ControlMessage
{
    public override ControlType Type => ControlType.SecureAttention;

    protected override void WriteFields(ControlWriter writer)
    {
    }
}

/// <summary>Client to host, for clock offset and round-trip time.</summary>
public sealed record Ping(long ClientMicros) : ControlMessage
{
    public override ControlType Type => ControlType.Ping;

    protected override void WriteFields(ControlWriter writer) => writer.WriteInt64(ClientMicros);
}

public sealed record Pong(long ClientMicros, long HostMicros) : ControlMessage
{
    public override ControlType Type => ControlType.Pong;

    protected override void WriteFields(ControlWriter writer)
    {
        writer.WriteInt64(ClientMicros);
        writer.WriteInt64(HostMicros);
    }
}

/// <summary>Either side: the sender is closing the connection because of this problem.</summary>
public sealed record ErrorMessage(string Message) : ControlMessage
{
    public override ControlType Type => ControlType.Error;

    protected override void WriteFields(ControlWriter writer) => writer.WriteString(Message);
}

/// <summary>Host to client: something to tell the user that does not end the session, such as a monitor that could not be opened.</summary>
public sealed record Notice(string Message) : ControlMessage
{
    public override ControlType Type => ControlType.Notice;

    protected override void WriteFields(ControlWriter writer) => writer.WriteString(Message);
}

/// <summary>
/// Host to client: a cursor image, sent once per <paramref name="Id"/> before a <see cref="CursorState"/> uses it.
/// The fields follow Win32's ICONINFO. <paramref name="Mask"/> is 1 bit per pixel, rows padded to 16 bits, top row
/// first: the AND mask, followed by the XOR mask when <paramref name="Color"/> is empty (a monochrome cursor, which
/// can invert the screen). <paramref name="Color"/> is 32-bit BGRA, top row first.
/// </summary>
public sealed record CursorShape(uint Id, ushort HotX, ushort HotY, ushort Width, ushort Height, byte[] Mask, byte[] Color) : ControlMessage
{
    public override ControlType Type => ControlType.CursorShape;

    public static int MaskStride(int width) => ((width + 15) / 16) * 2;

    /// <summary>A monochrome cursor's mask holds the AND and the XOR rows.</summary>
    public static int MaskRows(int height, bool monochrome) => monochrome ? height * 2 : height;

    protected override void WriteFields(ControlWriter writer)
    {
        writer.WriteUInt32(Id);
        writer.WriteUInt16(HotX);
        writer.WriteUInt16(HotY);
        writer.WriteUInt16(Width);
        writer.WriteUInt16(Height);
        writer.WriteBytes(Mask);
        writer.WriteBytes(Color);
    }
}

/// <summary>Host to client: the cursor the host shows now, or that it hides it (as games do while they own the mouse).</summary>
public sealed record CursorState(uint Id, bool Visible) : ControlMessage
{
    public override ControlType Type => ControlType.CursorState;

    protected override void WriteFields(ControlWriter writer)
    {
        writer.WriteUInt32(Id);
        writer.WriteBool(Visible);
    }
}
