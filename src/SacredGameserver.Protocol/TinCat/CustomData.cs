using System.Buffers.Binary;

namespace SacredGameserver.Protocol.TinCat;

/// <summary>
/// The body of a CUSTOMDATA message: a module id and a message type (both u16) in front of the application data.
/// </summary>
public static class CustomData
{
    public const int HeaderSize = 4;

    /// <summary>Module of the game connection between sacred.exe and gameserver.exe.</summary>
    public const ushort GameModule = 9911;

    /// <summary>Module of the lobby connection.</summary>
    public const ushort LobbyModule = 9910;

    public static bool TryRead(ReadOnlyMemory<byte> body, out ushort module, out ushort type, out ReadOnlyMemory<byte> data)
    {
        module = type = 0;
        data = default;
        if (body.Length < HeaderSize)
        {
            return false;
        }
        module = BinaryPrimitives.ReadUInt16LittleEndian(body.Span);
        type = BinaryPrimitives.ReadUInt16LittleEndian(body.Span[2..]);
        data = body[HeaderSize..];
        return true;
    }

    public static byte[] Create(ushort module, ushort type, ReadOnlySpan<byte> data)
    {
        var body = new byte[HeaderSize + data.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(body, module);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(2), type);
        data.CopyTo(body.AsSpan(HeaderSize));
        return body;
    }
}
