using System.Net.Quic;
using Quadrant.Protocol;

namespace Quadrant.Transport.Control;

/// <summary>
/// Sends this side's clipboard and takes the peer's, one transfer per clipboard. A newer clipboard aborts one still on
/// its way. A clipboard this side last sent or took is not sent again, so two ends that share one clipboard (a client
/// and a host on the same PC) do not echo it back and forth.
/// </summary>
public sealed class ClipboardLink
{
    private readonly Lock _lock = new();
    private CancellationTokenSource? _sending;
    private byte[]? _lastSent;
    private byte[]? _lastReceived;

    /// <summary>Returns false when the content was not sent: it was already known, a newer one took its place, or the connection failed.</summary>
    public async Task<bool> SendAsync(PeerConnection connection, ClipboardContent content, CancellationToken cancellationToken)
    {
        var fingerprint = content.Fingerprint();
        CancellationTokenSource sending;
        lock (_lock)
        {
            if (Same(fingerprint, _lastSent) || Same(fingerprint, _lastReceived))
                return false;

            _lastSent = fingerprint;
            _sending?.Cancel();
            _sending = sending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        }

        try
        {
            await using var stream = await connection.OpenTransferAsync(sending.Token).ConfigureAwait(false);
            await content.WriteAsync(stream, sending.Token).ConfigureAwait(false);
            stream.CompleteWrites();
            return true;
        }
        catch (OperationCanceledException) when (sending.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception e) when (e is QuicException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Not delivered, so the same clipboard may be sent again.
            lock (_lock)
            {
                if (_lastSent == fingerprint)
                    _lastSent = null;
            }

            return false;
        }
        finally
        {
            lock (_lock)
            {
                if (_sending == sending)
                    _sending = null;
            }

            sending.Dispose();
        }
    }

    /// <summary>
    /// Takes the peer's clipboards, one at a time, until the connection ends. A transfer the peer aborted, or that is
    /// malformed, is skipped.
    /// </summary>
    public async Task ReceiveAsync(PeerConnection connection, Func<ClipboardContent, Task> received, CancellationToken cancellationToken)
    {
        while (true)
        {
            ClipboardContent content;
            var stream = await connection.AcceptTransferAsync(cancellationToken).ConfigureAwait(false);
            await using (stream)
            {
                try
                {
                    content = await ClipboardContent.ReadAsync(stream, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception e) when (e is QuicException { QuicError: QuicError.StreamAborted } or EndOfStreamException or InvalidDataException)
                {
                    continue;
                }
            }

            lock (_lock)
                _lastReceived = content.Fingerprint();

            await received(content).ConfigureAwait(false);
        }
    }

    private static bool Same(byte[] fingerprint, byte[]? other) => other is not null && fingerprint.AsSpan().SequenceEqual(other);
}
