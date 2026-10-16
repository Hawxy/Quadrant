using System.Security.Cryptography;
using Quadrant.Protocol;

namespace Quadrant.Transport.Media;

/// <summary>
/// AES-256-GCM over media datagrams. The first <see cref="MediaPacket.HeaderLength"/> bytes are the nonce,
/// the whole plaintext header is authenticated, and the tag follows the ciphertext. One instance per thread.
/// </summary>
public sealed class PacketCipher : IDisposable
{
    private readonly AesGcm _aes;

    public PacketCipher(ReadOnlySpan<byte> key)
    {
        if (key.Length != MediaPacket.KeyLength)
            throw new ArgumentException($"Media keys are {MediaPacket.KeyLength} bytes.", nameof(key));

        _aes = new AesGcm(key, MediaPacket.TagLength);
    }

    public static byte[] NewKey() => RandomNumberGenerator.GetBytes(MediaPacket.KeyLength);

    /// <summary>Encrypts the payload that follows a header of <paramref name="headerLength"/> bytes in place and appends the tag; returns the datagram length.</summary>
    public int Seal(Span<byte> datagram, int headerLength, int payloadLength) =>
        Seal(datagram, headerLength, datagram.Slice(headerLength, payloadLength));

    /// <summary>Encrypts <paramref name="plaintext"/> into the datagram after its header and appends the tag; returns the datagram length.</summary>
    public int Seal(Span<byte> datagram, int headerLength, ReadOnlySpan<byte> plaintext)
    {
        var payload = datagram.Slice(headerLength, plaintext.Length);
        var tag = datagram.Slice(headerLength + plaintext.Length, MediaPacket.TagLength);
        _aes.Encrypt(datagram[..MediaPacket.HeaderLength], plaintext, payload, tag, datagram[..headerLength]);
        return headerLength + plaintext.Length + MediaPacket.TagLength;
    }

    /// <summary>Authenticates and decrypts in place; returns the payload length, or -1 if the datagram was not sealed with this key.</summary>
    public int Open(Span<byte> datagram, int headerLength)
    {
        var payloadLength = datagram.Length - headerLength - MediaPacket.TagLength;
        if (payloadLength < 0)
            return -1;

        var payload = datagram.Slice(headerLength, payloadLength);
        try
        {
            _aes.Decrypt(datagram[..MediaPacket.HeaderLength], payload, datagram.Slice(headerLength + payloadLength, MediaPacket.TagLength), payload, datagram[..headerLength]);
            return payloadLength;
        }
        catch (CryptographicException)
        {
            return -1;
        }
    }

    public void Dispose() => _aes.Dispose();
}
