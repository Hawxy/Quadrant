using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Quadrant.Protocol;

/// <summary>One clipboard format and its bytes, as Windows keeps them in global memory.</summary>
/// <param name="Format">One of <see cref="ClipboardContent.Formats"/>.</param>
public sealed record ClipboardItem(string Format, byte[] Data);

/// <summary>
/// What one side copied, sent whole over its own unidirectional QUIC stream: a format count, then per format a 16-bit
/// name length, the UTF-8 name, a 32-bit data length and the data, little-endian.
/// </summary>
public sealed record ClipboardContent(IReadOnlyList<ClipboardItem> Items)
{
    /// <summary>The most both ends send or accept for one clipboard.</summary>
    public const int MaxLength = 64 * 1024 * 1024;

    /// <summary>Text, HTML, rich text and images; other formats (files, application data) are not shared.</summary>
    public static readonly IReadOnlyList<string> Formats = [Text, Html, RichText, Png, Image];

    /// <summary>CF_UNICODETEXT: UTF-16, ending in a null.</summary>
    public const string Text = "Text";

    public const string Html = "HTML Format";

    public const string RichText = "Rich Text Format";

    public const string Png = "PNG";

    /// <summary>CF_DIBV5: a BITMAPV5HEADER, then the pixels.</summary>
    public const string Image = "Image";

    private const int MaxNameLength = 64;

    public long Length => Items.Sum(i => (long)i.Data.Length);

    /// <summary>Equal for equal content, so a side can tell a clipboard it already sent or took.</summary>
    public byte[] Fingerprint()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[4];
        foreach (var item in Items)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(item.Format));
            BinaryPrimitives.WriteInt32LittleEndian(length, item.Data.Length);
            hash.AppendData(length);
            hash.AppendData(item.Data);
        }

        return hash.GetHashAndReset();
    }

    public async Task WriteAsync(Stream stream, CancellationToken cancellationToken)
    {
        if (Items.Count > Formats.Count || Length > MaxLength)
            throw new InvalidOperationException("The clipboard holds more than can be sent.");

        var header = new byte[1 + Items.Count * (2 + MaxNameLength * 3 + 4)];
        var position = 0;
        header[position++] = (byte)Items.Count;
        foreach (var item in Items)
        {
            var nameLength = Encoding.UTF8.GetBytes(item.Format, header.AsSpan(position + 2));
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(position), (ushort)nameLength);
            position += 2 + nameLength;
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(position), item.Data.Length);
            position += 4;
        }

        await stream.WriteAsync(header.AsMemory(0, position), cancellationToken).ConfigureAwait(false);
        foreach (var item in Items)
            await stream.WriteAsync(item.Data, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads what <see cref="WriteAsync"/> wrote; throws <see cref="InvalidDataException"/> on anything else.</summary>
    public static async Task<ClipboardContent> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxNameLength];
        await stream.ReadExactlyAsync(buffer.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
        var count = buffer[0];
        if (count > Formats.Count)
            throw new InvalidDataException($"A clipboard of {count} formats is more than can be shared.");

        var headers = new (string Format, int Length)[count];
        long total = 0;
        for (var i = 0; i < count; i++)
        {
            await stream.ReadExactlyAsync(buffer.AsMemory(0, 2), cancellationToken).ConfigureAwait(false);
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(buffer);
            if (nameLength > MaxNameLength)
                throw new InvalidDataException("A clipboard format's name is too long.");

            await stream.ReadExactlyAsync(buffer.AsMemory(0, nameLength), cancellationToken).ConfigureAwait(false);
            var format = Encoding.UTF8.GetString(buffer, 0, nameLength);
            await stream.ReadExactlyAsync(buffer.AsMemory(0, 4), cancellationToken).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadInt32LittleEndian(buffer);
            total += length;
            if (length < 0 || total > MaxLength)
                throw new InvalidDataException("The clipboard is larger than can be shared.");

            headers[i] = (format, length);
        }

        var items = new ClipboardItem[count];
        for (var i = 0; i < count; i++)
        {
            var data = new byte[headers[i].Length];
            await stream.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);
            items[i] = new ClipboardItem(headers[i].Format, data);
        }

        return new ClipboardContent(items);
    }
}
