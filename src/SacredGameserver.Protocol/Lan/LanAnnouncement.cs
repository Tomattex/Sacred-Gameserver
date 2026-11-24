using System.Buffers.Binary;
using System.Net;
using System.Text;
using SacredGameserver.Protocol.Lobby;

namespace SacredGameserver.Protocol.Lan;

/// <summary>
/// The datagram a gameserver broadcasts to the LAN game list (network object +0x596C, sent by 0x4E99A0), 0xAE bytes
/// before packing:
/// <code>
/// +0x00 u16        version check (<see cref="ProtocolVersion.Check"/>)
/// +0x02 u16        TCP port players connect to
/// +0x04 u32        IPv4 address, host byte order; sacred.exe connects to it, not to the datagram's sender
/// +0x08 u32        <see cref="ServerFlags"/>
/// +0x0C u8         players
/// +0x0D u8         maximum players
/// +0x0E wchar[80]  session name, UTF-16LE, zero-terminated
/// </code>
/// </summary>
public sealed record LanAnnouncement(
    ushort VersionCheck,
    ushort Port,
    IPAddress Address,
    ServerFlags Flags,
    byte Players,
    byte MaxPlayers,
    string Name)
{
    public const int Size = 0xAE;
    private const int NameOffset = 0x0E;
    private const int NameChars = (Size - NameOffset) / 2;

    public byte[] ToPlain()
    {
        var data = new byte[Size];
        BinaryPrimitives.WriteUInt16LittleEndian(data, VersionCheck);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2), Port);
        var ip = Address.MapToIPv4().GetAddressBytes();
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), BinaryPrimitives.ReadUInt32BigEndian(ip));
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8), (uint)Flags);
        data[0x0C] = Players;
        data[0x0D] = MaxPlayers;
        var name = Name.Length >= NameChars ? Name[..(NameChars - 1)] : Name;
        Encoding.Unicode.GetBytes(name, data.AsSpan(NameOffset));
        return data;
    }

    public byte[] ToDatagram() => MemoryPacking.Pack(ToPlain());

    public static bool TryParse(ReadOnlySpan<byte> datagram, out LanAnnouncement announcement)
    {
        announcement = null!;
        if (!MemoryPacking.TryUnpack(datagram, Size, out var plain) || plain.Length != Size)
        {
            return false;
        }
        Span<byte> ip = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(ip, BinaryPrimitives.ReadUInt32LittleEndian(plain.AsSpan(4)));
        var nameBytes = plain.AsSpan(NameOffset);
        var nameLength = 0;
        while (nameLength < NameChars && BinaryPrimitives.ReadUInt16LittleEndian(nameBytes[(nameLength * 2)..]) != 0)
        {
            nameLength++;
        }
        announcement = new LanAnnouncement(
            BinaryPrimitives.ReadUInt16LittleEndian(plain),
            BinaryPrimitives.ReadUInt16LittleEndian(plain.AsSpan(2)),
            new IPAddress(ip),
            (ServerFlags)BinaryPrimitives.ReadUInt32LittleEndian(plain.AsSpan(8)),
            plain[0x0C],
            plain[0x0D],
            Encoding.Unicode.GetString(nameBytes[..(nameLength * 2)]));
        return true;
    }
}
