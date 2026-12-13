using System.Net;
using System.Net.Quic;

namespace Quadrant.Transport.Control;

/// <summary>
/// An authenticated QUIC connection: the control stream, plus unidirectional streams that each carry one transfer
/// (such as a clipboard) without holding up control messages.
/// </summary>
public abstract class PeerConnection(QuicConnection connection, ControlChannel control, bool paired) : IAsyncDisposable
{
    public ControlChannel Control { get; } = control;

    /// <summary>True when this connection paired the two ends.</summary>
    public bool Paired { get; } = paired;

    public IPEndPoint RemoteEndPoint => connection.RemoteEndPoint;

    /// <summary>Waits until the peer allows another transfer (<see cref="QuicSettings.MaxTransfers"/> at once).</summary>
    public ValueTask<QuicStream> OpenTransferAsync(CancellationToken cancellationToken) =>
        connection.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, cancellationToken);

    public ValueTask<QuicStream> AcceptTransferAsync(CancellationToken cancellationToken) => connection.AcceptInboundStreamAsync(cancellationToken);

    public ValueTask DisposeAsync() => QuicSettings.CloseAsync(connection, Control);
}
