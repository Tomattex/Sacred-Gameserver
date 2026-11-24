using System.Buffers.Binary;
using System.IO.Compression;

namespace SacredGameserver.Protocol.Game;

/// <summary>
/// The block format game messages travel in (CompressMessage 0x491F80 / UncompressMessage 0x4921F0).
/// <code>
/// +0  6 bytes  sizes, nibble-interleaved: the low nibbles of bytes 0..4 are the packed size (20 bits),
///              the high nibbles of bytes 0..5 are bits 4..27 of the plain size and the low nibble
///              of byte 5 is its bits 0..3. A packed size of 0 means the block is XOR-chained.
/// +6  u32      <see cref="MessageChecksum"/> of the payload
/// +10          payload: zlib stream, or the plain bytes XOR-chained (see <see cref="XorChain"/>)
/// </code>
/// The original compresses blocks of 0x50 bytes or more and XOR-chains smaller ones.
/// </summary>
public static class MessagePacking
{
    public const int HeaderSize = 10;
    public const int MaxPlainSize = 0x3FFFFF;
    public const int CompressThreshold = 0x50;

    public static byte[] Pack(ReadOnlySpan<byte> plain, CompressionLevel level = CompressionLevel.Fastest)
    {
        if (plain.Length > MaxPlainSize)
        {
            throw new ArgumentException($"Block of {plain.Length} bytes is too large.", nameof(plain));
        }

        byte[] payload;
        int packedSize;
        if (plain.Length < CompressThreshold)
        {
            payload = new byte[plain.Length];
            XorChain.Encode(plain, payload);
            packedSize = 0;
        }
        else
        {
            payload = Deflate(plain, level);
            packedSize = payload.Length;
        }

        var block = new byte[HeaderSize + payload.Length];
        WriteHeader(block, packedSize, plain.Length, MessageChecksum.Compute(payload));
        payload.CopyTo(block.AsSpan(HeaderSize));
        return block;
    }

    public static bool TryUnpack(ReadOnlySpan<byte> block, out byte[] plain, out string? error)
    {
        plain = [];
        if (block.Length < HeaderSize)
        {
            error = "block shorter than its header";
            return false;
        }

        ReadHeader(block, out var packedSize, out var plainSize, out var checksum);
        if (plainSize > MaxPlainSize)
        {
            error = $"plain size {plainSize} too large";
            return false;
        }

        var payloadLength = packedSize == 0 ? plainSize : packedSize;
        if (block.Length - HeaderSize < payloadLength)
        {
            error = $"payload of {payloadLength} bytes announced, {block.Length - HeaderSize} received";
            return false;
        }

        var payload = block.Slice(HeaderSize, payloadLength);
        if (MessageChecksum.Compute(payload) != checksum)
        {
            error = "checksum mismatch";
            return false;
        }

        if (packedSize == 0)
        {
            plain = new byte[plainSize];
            XorChain.Decode(payload, plain);
        }
        else
        {
            plain = Inflate(payload, plainSize);
            if (plain.Length != plainSize)
            {
                error = $"inflated {plain.Length} bytes, header says {plainSize}";
                return false;
            }
        }

        error = null;
        return true;
    }

    internal static void WriteHeader(Span<byte> header, int packedSize, int plainSize, uint checksum)
    {
        var p = (uint)packedSize;
        var u = (uint)plainSize;
        header[0] = (byte)((((u >> 4) & 0xF) << 4) | (p & 0xF));
        header[1] = (byte)((((u >> 8) & 0xF) << 4) | ((p >> 4) & 0xF));
        header[2] = (byte)((((u >> 12) & 0xF) << 4) | ((p >> 8) & 0xF));
        header[3] = (byte)((((u >> 16) & 0xF) << 4) | ((p >> 12) & 0xF));
        header[4] = (byte)((((u >> 20) & 0xF) << 4) | ((p >> 16) & 0xF));
        header[5] = (byte)((((u >> 24) & 0xF) << 4) | (u & 0xF));
        BinaryPrimitives.WriteUInt32LittleEndian(header[6..], checksum);
    }

    internal static void ReadHeader(ReadOnlySpan<byte> header, out int packedSize, out int plainSize, out uint checksum)
    {
        packedSize = (header[0] & 0xF)
            | (header[1] & 0xF) << 4
            | (header[2] & 0xF) << 8
            | (header[3] & 0xF) << 12
            | (header[4] & 0xF) << 16;
        plainSize = (header[5] & 0xF)
            | (header[0] >> 4) << 4
            | (header[1] >> 4) << 8
            | (header[2] >> 4) << 12
            | (header[3] >> 4) << 16
            | (header[4] >> 4) << 20
            | (header[5] >> 4) << 24;
        checksum = BinaryPrimitives.ReadUInt32LittleEndian(header[6..]);
    }

    private static byte[] Deflate(ReadOnlySpan<byte> plain, CompressionLevel level)
    {
        using var output = new MemoryStream(plain.Length / 2 + 16);
        using (var z = new ZLibStream(output, level, leaveOpen: true))
        {
            z.Write(plain);
        }
        return output.ToArray();
    }

    private static byte[] Inflate(ReadOnlySpan<byte> payload, int plainSize)
    {
        using var input = new MemoryStream(payload.ToArray());
        using var z = new ZLibStream(input, CompressionMode.Decompress);
        var plain = new byte[plainSize];
        var read = 0;
        while (read < plainSize)
        {
            var n = z.Read(plain, read, plainSize - read);
            if (n == 0)
            {
                return plain[..read];
            }
            read += n;
        }
        return plain;
    }
}

/// <summary>
/// The XOR chain Sacred uses for small blocks: each little-endian dword is XORed with the previous
/// cipher dword plus 0xB5D6C7A3, the first with the plain length; trailing bytes (length % 4) stay as they are.
/// </summary>
public static class XorChain
{
    private const uint Key = 0xB5D6C7A3;

    public static void Encode(ReadOnlySpan<byte> plain, Span<byte> cipher)
    {
        var prev = (uint)plain.Length;
        var words = plain.Length / 4;
        for (var i = 0; i < words; i++)
        {
            prev = (prev + Key) ^ BinaryPrimitives.ReadUInt32LittleEndian(plain[(i * 4)..]);
            BinaryPrimitives.WriteUInt32LittleEndian(cipher[(i * 4)..], prev);
        }
        plain[(words * 4)..].CopyTo(cipher[(words * 4)..]);
    }

    public static void Decode(ReadOnlySpan<byte> cipher, Span<byte> plain)
    {
        var prev = (uint)cipher.Length;
        var words = cipher.Length / 4;
        for (var i = 0; i < words; i++)
        {
            var c = BinaryPrimitives.ReadUInt32LittleEndian(cipher[(i * 4)..]);
            BinaryPrimitives.WriteUInt32LittleEndian(plain[(i * 4)..], (prev + Key) ^ c);
            prev = c;
        }
        cipher[(words * 4)..].CopyTo(plain[(words * 4)..]);
    }
}
