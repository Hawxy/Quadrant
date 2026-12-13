using System.Buffers.Binary;
using System.Net.Quic;
using Quadrant.Protocol;

namespace Quadrant.Transport.Control;

/// <summary>The peer sent an <see cref="ErrorMessage"/> or a message the protocol does not allow at that point.</summary>
public class ControlProtocolException(string message) : Exception(message);

/// <summary>The host does not know this client, and the client had no way to ask for the PIN the host shows.</summary>
public sealed class PairingRequiredException() : ControlProtocolException("The host requires pairing: enter the PIN it shows.");

/// <summary>A host other than the one expected answered at the address.</summary>
public sealed class HostMismatchException(string host) : ControlProtocolException($"Another PC answered at {host}. If that PC was set up again, forget it and pair with it again.");

/// <summary>The user did not enter the PIN the host showed.</summary>
public sealed class PairingCanceledException() : ControlProtocolException("Pairing was canceled.");

/// <summary>
/// Length-prefixed <see cref="ControlMessage"/>s over one bidirectional stream (a QUIC stream, or a pipe in tests).
/// Sends are serialized, so any thread may send; one reader receives.
/// </summary>
public sealed class ControlChannel(Stream stream) : IAsyncDisposable
{
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ControlWriter _writer = new();
    private readonly byte[] _lengthBuffer = new byte[4];

    public async ValueTask SendAsync(ControlMessage message, CancellationToken cancellationToken = default)
    {
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _writer.Clear();
            _writer.WriteUInt32(0);
            message.Write(_writer);
            var frame = _writer.Written.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)(frame.Length - 4));
            await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>Waits for the next message; throws <see cref="EndOfStreamException"/> when the peer closes the stream.</summary>
    public async ValueTask<ControlMessage> ReceiveAsync(CancellationToken cancellationToken = default)
    {
        await stream.ReadExactlyAsync(_lengthBuffer, cancellationToken).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(_lengthBuffer);
        if (length is < 2 or > ControlMessage.MaxLength)
            throw new ControlProtocolException($"A control message of {length} bytes is outside the allowed size.");

        var body = new byte[length];
        await stream.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);
        return ControlMessage.Read(body);
    }

    /// <summary>Receives a message of one type; the peer's <see cref="ErrorMessage"/> or any other type throws.</summary>
    public async ValueTask<T> ReceiveAsync<T>(CancellationToken cancellationToken = default)
        where T : ControlMessage
    {
        var message = await ReceiveAsync(cancellationToken).ConfigureAwait(false);
        return message switch
        {
            T expected => expected,
            ErrorMessage error => throw new ControlProtocolException(error.Message),
            _ => throw new ControlProtocolException($"Expected {typeof(T).Name} but received {message.Type}."),
        };
    }

    /// <summary>Tells the peer why the connection is closing; errors sending it are ignored.</summary>
    public async ValueTask SendErrorAsync(string message)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await SendAsync(new ErrorMessage(message), timeout.Token).ConfigureAwait(false);
            if (stream is QuicStream quic)
                quic.CompleteWrites();
        }
        catch (Exception e) when (e is QuicException or OperationCanceledException or ObjectDisposedException or IOException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stream.DisposeAsync().ConfigureAwait(false);
        _sendLock.Dispose();
    }
}
