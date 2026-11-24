using System.Buffers.Binary;
using System.Text;

namespace SacredGameserver.Protocol.Game;

/// <summary>A data file whose checksum players report in their first contact.</summary>
/// <param name="Path">Relative to the game folder; null where the file is not identified yet.</param>
/// <param name="Offset">Offset of the checksum in the first contact body.</param>
/// <param name="MismatchBit">Bit of the file in the mismatch mask of <see cref="MessageType.Refused"/>.</param>
/// <param name="Optional">A missing file has the checksum 0xFFFFFFFF instead of failing the start.</param>
public sealed record DataFile(string? Path, int Offset, uint MismatchBit, bool Optional = false);

/// <summary>
/// Body of <see cref="MessageType.FirstContact"/> (handled by gameserver.exe 0x4EB0A0):
/// <code>
/// +0x000 i32       lobby id of the player (-1 without lobby)
/// +0x004 u16       version check (<see cref="ProtocolVersion.Check"/>)
/// +0x006 u8        unknown, shown in the player list
/// +0x007 u8        hero class
/// +0x008 u8        data flow setting: 1 MODEM/ISDN, 2 LAN
/// +0x009 u8        nonzero: skip the level requirement check
/// +0x00E u32[...]  data file checksums, see <see cref="DataFiles"/>
/// +0x08A wchar[128] player name
/// +0x18A u8[556]   hero summary (class, level, ...), copied into the player list
/// </code>
/// </summary>
public sealed class FirstContact
{
    public const int NameOffset = 0x8A;
    public const int NameBytes = 256;
    public const int HeroOffset = 0x18A;
    public const int HeroBytes = 139 * 4;
    public const int MinimumSize = HeroOffset + HeroBytes;

    /// <summary>Checksum table, in the order gameserver.exe 0x493EA0 computes it.</summary>
    public static readonly IReadOnlyList<DataFile> DataFiles =
    [
        new(@"Pak\Creature.pak", 0x0E, 1u << 0),
        new(@"Pak\Weapon.pak", 0x12, 1u << 1),
        new(@"Pak\Items.pak", 0x36, 1u << 2),
        .. Enumerable.Range(0, 16).Select(i => new DataFile($@"Pak\Items{i:D2}.pak", 0x3A + i * 4, 1u << (3 + i), Optional: true)),
        new(@"Bin\Balance.bin", 0x16, 1u << 19),
        new(null, 0x1A, 1u << 20),
        new(@"Bin\World.bin", 0x1E, 1u << 21),
        new(@"Bin\World2.bin", 0x22, 1u << 22),
        new(@"Bin\Wea.bin", 0x26, 1u << 23),
        new(null, 0x2A, 1u << 24),
    ];

    private FirstContact(byte[] body)
    {
        Body = body;
    }

    public byte[] Body { get; }
    public int LobbyId => BinaryPrimitives.ReadInt32LittleEndian(Body);
    public ushort VersionCheck => BinaryPrimitives.ReadUInt16LittleEndian(Body.AsSpan(4));
    public byte Unknown6 => Body[6];

    /// <summary>Hero class (1..9 as the object type); shown in the player list.</summary>
    public byte HeroClass => Body[7];
    public byte DataFlow => Body[8];
    public bool SkipLevelCheck => Body[9] != 0;
    public ReadOnlySpan<byte> Hero => Body.AsSpan(HeroOffset, HeroBytes);

    public string Name
    {
        get
        {
            var span = Body.AsSpan(NameOffset, NameBytes);
            var chars = 0;
            while (chars < NameBytes / 2 && BinaryPrimitives.ReadUInt16LittleEndian(span[(chars * 2)..]) != 0)
            {
                chars++;
            }
            return Encoding.Unicode.GetString(span[..(chars * 2)]);
        }
    }

    public uint Checksum(DataFile file) => BinaryPrimitives.ReadUInt32LittleEndian(Body.AsSpan(file.Offset));

    public static bool TryParse(ReadOnlySpan<byte> body, out FirstContact firstContact)
    {
        firstContact = null!;
        if (body.Length < MinimumSize)
        {
            return false;
        }
        firstContact = new FirstContact(body.ToArray());
        return true;
    }
}

/// <summary>Reasons in <see cref="MessageType.Refused"/> (FIRSTCONTACT ERROR #n).</summary>
public enum RefuseReason : uint
{
    Version = 1,
    LobbyIdInUse = 2,
    LevelRequirements = 3,
    DataFiles = 6,
}
