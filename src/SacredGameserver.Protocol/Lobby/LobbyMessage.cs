using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace SacredGameserver.Protocol.Lobby;

/// <summary>Lobby message types (module 9910) the gameserver sends or receives.</summary>
public enum LobbyMessageType : ushort
{
    SendPublicData = 11,
    ServerLoginRequest = 12,
    ServerChangePublicInfo = 13,
    ServerLogout = 14,
    LobbyResult = 15,
    ReceiveClientPublicDataFromServer = 18,
    ServerRequestsClientsPublicData = 19,
    SendPrivateChatMessage = 33,
    Kick = 34,
    ServerLoginResult = 38,
    UserJoinedServer = 45,
    UserLeftServer = 46,
    UserKickedFromServer = 47,
    ServerImportantMessage = 49,
    ServerShutdown = 50,
}

/// <summary>
/// The 14-byte header in front of every lobby message, after the CUSTOMDATA prefix (gameserver.exe 0x48B800):
/// <code>
/// +0x00 u16 type (repeats the CUSTOMDATA type)
/// +0x02 u32 key, fixed per type
/// +0x06 u32 length, header included
/// +0x0A u32 0x47 (the lobby server does not check it)
/// </code>
/// </summary>
public static class LobbyMessage
{
    public const int HeaderSize = 14;
    private const uint Trailer = 0x47;

    private static readonly Dictionary<LobbyMessageType, uint> Keys = new()
    {
        [LobbyMessageType.SendPublicData] = 0xDDCCBB11,
        [LobbyMessageType.ServerLoginRequest] = 0xDDCCBB12,
        [LobbyMessageType.ServerChangePublicInfo] = 0xDDCCBB13,
        [LobbyMessageType.ServerLogout] = 0xDDCCBB14,
        [LobbyMessageType.LobbyResult] = 0xDDCCBB15,
        [LobbyMessageType.ReceiveClientPublicDataFromServer] = 0xDDCCBB18,
        [LobbyMessageType.ServerRequestsClientsPublicData] = 0xDDCCBB19,
        [LobbyMessageType.SendPrivateChatMessage] = 0xDDCCBB27,
        [LobbyMessageType.Kick] = 0xDDCCBB28,
        [LobbyMessageType.ServerLoginResult] = 0xDDCCBB2C,
        [LobbyMessageType.UserJoinedServer] = 0xDDCCBB2E,
        [LobbyMessageType.UserLeftServer] = 0xDDCCBB2F,
        [LobbyMessageType.UserKickedFromServer] = 0xDDCCBB30,
        [LobbyMessageType.ServerImportantMessage] = 0xDDCCBB32,
        [LobbyMessageType.ServerShutdown] = 0xDDCCBB33,
    };

    /// <summary>The application data of a CUSTOMDATA message to the lobby: header and payload.</summary>
    public static byte[] Create(LobbyMessageType type, ReadOnlySpan<byte> payload)
    {
        var data = new byte[HeaderSize + payload.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(data, (ushort)type);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(2), Keys.GetValueOrDefault(type));
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(6), data.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(10), Trailer);
        payload.CopyTo(data.AsSpan(HeaderSize));
        return data;
    }

    public static bool TryRead(ReadOnlyMemory<byte> data, out LobbyMessageType type, out ReadOnlyMemory<byte> payload)
    {
        type = 0;
        payload = default;
        if (data.Length < HeaderSize)
        {
            return false;
        }
        type = (LobbyMessageType)BinaryPrimitives.ReadUInt16LittleEndian(data.Span);
        payload = data[HeaderSize..];
        return true;
    }

    /// <summary>Text fields of lobby messages: 8-bit, zero-terminated (Windows-1252 in the client).</summary>
    public static string ReadText(ReadOnlySpan<byte> field)
    {
        var end = field.IndexOf((byte)0);
        return Encoding.Latin1.GetString(end < 0 ? field : field[..end]);
    }

    public static void WriteText(Span<byte> field, string text)
    {
        var n = Math.Min(text.Length, field.Length - 1);
        for (var i = 0; i < n; i++)
        {
            field[i] = text[i] < 256 ? (byte)text[i] : (byte)'?';
        }
    }
}

/// <summary>
/// The server info the lobby lists (ServerLoginRequest / ServerChangePublicInfo / ServerLogout, 116 bytes;
/// filled by gameserver.exe 0x48C650).
/// </summary>
public sealed record ServerInfo(
    string Name,
    IPAddress LanAddress,
    IPAddress ExternalAddress,
    int Port,
    int Players,
    int MaxPlayers,
    ServerFlags Flags,
    int ClientVersionCheck,
    int Channel)
{
    public const int Size = 116;

    /// <summary>The value gameserver.exe always sends.</summary>
    public const int NetworkVersion = 10;

    /// <summary>The lobby's "Open Net" channel, the one the original logs into.</summary>
    public const int OpenNetChannel = 5;

    public byte[] ToArray()
    {
        var data = new byte[Size];
        LobbyMessage.WriteText(data.AsSpan(0, 80), Name);
        LanAddress.MapToIPv4().GetAddressBytes().CopyTo(data, 80);
        ExternalAddress.MapToIPv4().GetAddressBytes().CopyTo(data, 84);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(88), Port);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(92), (short)Players);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(94), (short)MaxPlayers);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(96), (uint)Flags);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(100), 0);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(104), NetworkVersion);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(108), ClientVersionCheck);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(112), Channel);
        return data;
    }
}
