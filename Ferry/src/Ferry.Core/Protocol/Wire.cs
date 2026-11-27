using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Ferry.Core.Protocol;

internal sealed class ProtocolException(string message) : Exception(message);

internal readonly record struct ControlFrame(MessageType Type, byte[] Body);

/// <summary>
/// Frame layout: [int32 little-endian length][1 byte type][payload], where length covers the
/// type byte and payload. Control payloads are JSON (Brotli-compressed when large); piece
/// payloads are binary: [16-byte transfer id][int64 piece index][128-bit XXH3 hash][data].
/// </summary>
internal static class Wire
{
    public const int HeaderSize = 5;
    public const int PieceHeaderSize = 16 + 8 + 16;
    public const int PieceFrameOverhead = HeaderSize + PieceHeaderSize;
    /// <summary>Largest control message from a paired device (a manifest of a huge folder).</summary>
    public const int MaxControlPayload = 64 * 1024 * 1024;

    /// <summary>
    /// Largest message accepted before a device has proven it's paired. Hello and pairing messages
    /// are tiny; anything bigger is refused before any memory is allocated for it.
    /// </summary>
    public const int UntrustedMaxPayload = 16 * 1024;

    const byte CompressedFlag = 0x80;
    const int CompressionThreshold = 16 * 1024;

    public static byte[] EncodeControl<T>(MessageType type, T message, JsonTypeInfo<T> typeInfo)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, typeInfo);
        byte typeByte = (byte)type;
        if (payload.Length > CompressionThreshold)
        {
            payload = Compress(payload);
            typeByte |= CompressedFlag;
        }

        if (payload.Length > MaxControlPayload) throw new ProtocolException("Message is too large to send.");

        var frame = new byte[HeaderSize + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, payload.Length + 1);
        frame[4] = typeByte;
        payload.CopyTo(frame, HeaderSize);
        return frame;
    }

    public static async Task<ControlFrame> ReadControlAsync(Stream stream, byte[] headerBuffer, int maxPayload, CancellationToken cancellationToken)
    {
        await stream.ReadExactlyAsync(headerBuffer.AsMemory(0, HeaderSize), cancellationToken).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(headerBuffer);
        if (length < 1 || length > maxPayload + 1) throw new ProtocolException("Message is too large or malformed.");

        byte typeByte = headerBuffer[4];
        var type = (MessageType)(typeByte & ~CompressedFlag);
        if (type == MessageType.Piece) throw new ProtocolException("Unexpected piece frame on a control connection.");

        var body = new byte[length - 1];
        await stream.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);
        if ((typeByte & CompressedFlag) != 0) body = Decompress(body, maxPayload);
        return new ControlFrame(type, body);
    }

    public static T Parse<T>(ControlFrame frame, JsonTypeInfo<T> typeInfo)
    {
        try
        {
            return JsonSerializer.Deserialize(frame.Body, typeInfo) ?? throw new ProtocolException($"Empty {frame.Type} message.");
        }
        catch (JsonException ex)
        {
            throw new ProtocolException($"Malformed {frame.Type} message: {ex.Message}");
        }
    }

    public static void WritePieceHeader(Span<byte> buffer, Guid transferId, long pieceIndex, UInt128 hash, int dataLength)
    {
        BinaryPrimitives.WriteInt32LittleEndian(buffer, 1 + PieceHeaderSize + dataLength);
        buffer[4] = (byte)MessageType.Piece;
        if (!transferId.TryWriteBytes(buffer.Slice(5, 16))) throw new InvalidOperationException();
        BinaryPrimitives.WriteInt64LittleEndian(buffer.Slice(21, 8), pieceIndex);
        BinaryPrimitives.WriteUInt128LittleEndian(buffer.Slice(29, 16), hash);
    }

    public static (int DataLength, Guid TransferId, long PieceIndex, UInt128 Hash) ReadPieceHeader(ReadOnlySpan<byte> header, int maxPieceSize)
    {
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if ((MessageType)header[4] != MessageType.Piece) throw new ProtocolException("Unexpected frame on a data connection.");
        int dataLength = length - 1 - PieceHeaderSize;
        if (dataLength <= 0 || dataLength > maxPieceSize) throw new ProtocolException("Invalid piece length.");
        return (dataLength,
            new Guid(header.Slice(5, 16)),
            BinaryPrimitives.ReadInt64LittleEndian(header.Slice(21, 8)),
            BinaryPrimitives.ReadUInt128LittleEndian(header.Slice(29, 16)));
    }

    static byte[] Compress(byte[] data)
    {
        using var output = new MemoryStream(data.Length / 3);
        using (var brotli = new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            brotli.Write(data);
        }

        return output.ToArray();
    }

    static byte[] Decompress(byte[] data, int maxSize)
    {
        using var input = new MemoryStream(data);
        using var brotli = new BrotliStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream(data.Length * 4);
        var buffer = new byte[81920];
        int read;
        while ((read = brotli.Read(buffer)) > 0)
        {
            if (output.Length + read > maxSize) throw new ProtocolException("Message is too large.");
            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }
}
