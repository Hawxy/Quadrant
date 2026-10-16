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
    Ping = 20,
    Pong = 21,
    Error = 30,
}

/// <summary>
/// A message on the QUIC control stream. On the wire each is a 32-bit length, a 16-bit <see cref="ControlType"/>
/// and the fields in declaration order.
/// </summary>
public abstract record ControlMessage
{
    public const ushort ProtocolVersion = 1;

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
            ControlType.SessionStarted => new SessionStarted(reader.ReadUInt16(), reader.ReadBytes(), reader.ReadBytes()),
            ControlType.StreamStarted => new StreamStarted(
                reader.ReadByte(), reader.ReadString(), reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32()),
            ControlType.StreamEnded => new StreamEnded(reader.ReadByte(), reader.ReadString()),
            ControlType.Ping => new Ping(reader.ReadInt64()),
            ControlType.Pong => new Pong(reader.ReadInt64(), reader.ReadInt64()),
            ControlType.Error => new ErrorMessage(reader.ReadString()),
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
public sealed record MonitorInfo(string Id, string Name, uint Width, uint Height, uint RefreshMilliHertz, bool IsPrimary);

/// <summary>Host to client after authentication: the monitors the client can stream.</summary>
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
public sealed record StartStreams(IReadOnlyList<string> MonitorIds, uint MaxBitrateKbps, byte FecPercent, ushort MaxDatagram) : ControlMessage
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
    }

    internal static StartStreams ReadFields(ref ControlReader reader)
    {
        var ids = new string[reader.ReadByte()];
        for (var i = 0; i < ids.Length; i++)
            ids[i] = reader.ReadString();

        return new StartStreams(ids, reader.ReadUInt32(), reader.ReadByte(), reader.ReadUInt16());
    }
}

/// <summary>Host to client: where to send media datagrams and the session's AES-256-GCM keys, one per direction.</summary>
public sealed record SessionStarted(ushort MediaPort, byte[] HostToClientKey, byte[] ClientToHostKey) : ControlMessage
{
    public override ControlType Type => ControlType.SessionStarted;

    protected override void WriteFields(ControlWriter writer)
    {
        writer.WriteUInt16(MediaPort);
        writer.WriteBytes(HostToClientKey);
        writer.WriteBytes(ClientToHostKey);
    }
}

/// <summary>Host to client: a stream started. Stream ids are never reused within a session.</summary>
public sealed record StreamStarted(byte StreamId, string MonitorId, uint Width, uint Height, uint FrameRate, uint RefreshMilliHertz, uint BitrateKbps) : ControlMessage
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
    }
}

/// <summary>Host to client: a stream ended; after a mode change a new stream for the same monitor follows.</summary>
public sealed record StreamEnded(byte StreamId, string Reason) : ControlMessage
{
    public override ControlType Type => ControlType.StreamEnded;

    protected override void WriteFields(ControlWriter writer)
    {
        writer.WriteByte(StreamId);
        writer.WriteString(Reason);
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
