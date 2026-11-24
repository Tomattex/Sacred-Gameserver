using System.Buffers.Binary;
using System.Text;

namespace SacredGameserver.Protocol.TinCat;

/// <summary>
/// Body of LOGMEON (client to server) and LOGONACCEPTED (server to client): 52 bytes.
/// <code>
/// +0x00 u32      magic 0xDABAFBEF
/// +0x04 u32      connection id (LOGMEON: 0xEFFFFFEE; LOGONACCEPTED: the id the server assigns)
/// +0x08 char[32] user name ("user" from Sacred)
/// +0x28 char[8]  password ("passwor" from Sacred, "-" in the server's answer)
/// +0x30 u32      0
/// </code>
/// </summary>
public readonly record struct TinCatLogOn(uint ConnectionId, string User, string Password)
{
    public const int Size = 52;

    public static bool TryRead(ReadOnlySpan<byte> data, out TinCatLogOn logOn)
    {
        logOn = default;
        if (data.Length < Size || BinaryPrimitives.ReadUInt32LittleEndian(data) != TinCatHeader.Magic)
        {
            return false;
        }
        logOn = new TinCatLogOn(
            BinaryPrimitives.ReadUInt32LittleEndian(data[4..]),
            ReadString(data.Slice(8, 32)),
            ReadString(data.Slice(40, 8)));
        return true;
    }

    public byte[] ToArray()
    {
        var data = new byte[Size];
        BinaryPrimitives.WriteUInt32LittleEndian(data, TinCatHeader.Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), ConnectionId);
        WriteString(data.AsSpan(8, 32), User);
        WriteString(data.AsSpan(40, 8), Password);
        return data;
    }

    private static string ReadString(ReadOnlySpan<byte> field)
    {
        var end = field.IndexOf((byte)0);
        return Encoding.Latin1.GetString(end < 0 ? field : field[..end]);
    }

    private static void WriteString(Span<byte> field, string value)
    {
        var n = Math.Min(value.Length, field.Length - 1);
        Encoding.Latin1.GetBytes(value.AsSpan(0, n), field);
    }
}
