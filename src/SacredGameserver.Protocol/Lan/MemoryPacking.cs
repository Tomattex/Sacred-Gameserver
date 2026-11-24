using System.Buffers.Binary;
using System.IO.Compression;
using SacredGameserver.Protocol.Game;

namespace SacredGameserver.Protocol.Lan;

/// <summary>
/// The CompressMemory / UncompressMemory format (gameserver.exe 0x4918B0 / 0x491B00) the LAN announcement uses:
/// a u32 with the plain size, bit 27 set when the payload is XOR-chained instead of zlib-compressed.
/// </summary>
public static class MemoryPacking
{
    public const uint XorFlag = 0x0800_0000;

    public static byte[] Pack(ReadOnlySpan<byte> plain)
    {
        using var output = new MemoryStream();
        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(size, (uint)plain.Length);
        output.Write(size);
        using (var z = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            z.Write(plain);
        }
        return output.ToArray();
    }

    public static byte[] PackXor(ReadOnlySpan<byte> plain)
    {
        var packed = new byte[4 + plain.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(packed, (uint)plain.Length | XorFlag);
        XorChain.Encode(plain, packed.AsSpan(4));
        return packed;
    }

    public static bool TryUnpack(ReadOnlySpan<byte> packed, int maxSize, out byte[] plain)
    {
        plain = [];
        if (packed.Length < 4)
        {
            return false;
        }
        var header = BinaryPrimitives.ReadUInt32LittleEndian(packed);
        var size = (int)(header & ~XorFlag);
        if (size > maxSize || size < 0)
        {
            return false;
        }
        var payload = packed[4..];
        if ((header & XorFlag) != 0)
        {
            if (payload.Length < size)
            {
                return false;
            }
            plain = new byte[size];
            XorChain.Decode(payload[..size], plain);
            return true;
        }
        try
        {
            using var z = new ZLibStream(new MemoryStream(payload.ToArray()), CompressionMode.Decompress);
            plain = new byte[size];
            var read = 0;
            int n;
            while (read < size && (n = z.Read(plain, read, size - read)) > 0)
            {
                read += n;
            }
            return read == size;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }
}
