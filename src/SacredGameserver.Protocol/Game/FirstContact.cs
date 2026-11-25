using System.Buffers.Binary;
using System.Text;

namespace SacredGameserver.Protocol.Game;

/// <summary>How the checksum of a <see cref="DataFile"/> is formed (gameserver.exe 0x493EA0).</summary>
public enum DataFileRule
{
    /// <summary>The whole file.</summary>
    Whole,

    /// <summary>The whole file; 0xFFFFFFFF if it is missing.</summary>
    Optional,

    /// <summary>Always 0: the original's presence check after the table zeroes this entry.</summary>
    Zero,

    /// <summary>The first <c>count * 224</c> bytes, <c>count</c> being the file's first u32 (wpmod.bin).</summary>
    CountedRecords,

    /// <summary>Not computed by the server; the first player's value is the reference.</summary>
    FromFirstPlayer,
}

/// <summary>A data file whose checksum players report in their first contact.</summary>
/// <param name="Path">Relative to the game folder; null where the entry is not a file.</param>
/// <param name="Offset">Offset of the checksum in the first contact body.</param>
/// <param name="MismatchBit">Bit of the file in the mismatch mask of <see cref="MessageType.Refused"/>.</param>
public sealed record DataFile(string? Path, int Offset, uint MismatchBit, DataFileRule Rule = DataFileRule.Whole);

/// <summary>
/// Body of <see cref="MessageType.FirstContact"/> (handled by gameserver.exe 0x4EB0A0):
/// <code>
/// +0x000 i32       lobby id of the player (-1 without lobby)
/// +0x004 u16       version check (<see cref="ProtocolVersion.Check"/>)
/// +0x006 u8        the hero's save slot 1..8, its character block at the lobby; in the player list
/// +0x007 u8        hero class
/// +0x008 u8        data flow setting: 1 MODEM/ISDN, 2 LAN
/// +0x009 u8        nonzero: skip the level requirement check
/// +0x00E u32[...]  data file checksums, see <see cref="DataFiles"/>
/// +0x08A wchar[128] player name
/// +0x18A u8[556]   hero summary, copied into the player list: +0x00 u32 level, +0x04 u32 class, +0x08 name,
///                  +0xF3 u8 hardcore, +0xF9 u8 deaths (capped at 255), ...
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
        .. Enumerable.Range(0, 16).Select(i => new DataFile($@"Pak\Items{i:D2}.pak", 0x3A + i * 4, 1u << (3 + i),
            i == 13 ? DataFileRule.Zero : DataFileRule.Optional)),
        new(@"Bin\Balance.bin", 0x16, 1u << 19),
        new(@"Bin\wpmod.bin", 0x1A, 1u << 20, DataFileRule.CountedRecords),
        new(@"Bin\World.bin", 0x1E, 1u << 21),
        new(@"Bin\World2.bin", 0x22, 1u << 22),
        new(@"Bin\Wea.bin", 0x26, 1u << 23),
        new(null, 0x2A, 1u << 24, DataFileRule.FromFirstPlayer),
    ];

    /// <summary>The checksum a data file has under its rule; null if a required file is missing.</summary>
    public static uint? ChecksumOf(DataFile file, byte[]? content) => file.Rule switch
    {
        DataFileRule.Zero => 0,
        DataFileRule.Optional => content is null ? 0xFFFFFFFF : MessageChecksum.Compute(content),
        DataFileRule.Whole => content is null ? null : MessageChecksum.Compute(content),
        DataFileRule.CountedRecords when content is { Length: >= 4 } =>
            MessageChecksum.Compute(content.AsSpan(0, (int)Math.Min(content.Length,
                (long)BinaryPrimitives.ReadUInt32LittleEndian(content) * 224))),
        _ => null,
    };

    private FirstContact(byte[] body)
    {
        Body = body;
    }

    public byte[] Body { get; }
    public int LobbyId => BinaryPrimitives.ReadInt32LittleEndian(Body);
    public ushort VersionCheck => BinaryPrimitives.ReadUInt16LittleEndian(Body.AsSpan(4));
    public byte HeroSlot => Body[6];

    /// <summary>Hero class (1..9 as the object type); shown in the player list.</summary>
    public byte HeroClass => Body[7];
    public byte DataFlow => Body[8];
    public bool SkipLevelCheck => Body[9] != 0;
    public ReadOnlySpan<byte> Hero => Body.AsSpan(HeroOffset, HeroBytes);
    public uint HeroLevel => BinaryPrimitives.ReadUInt32LittleEndian(Body.AsSpan(HeroOffset));
    public bool Hardcore => Body[HeroOffset + 0xF3] != 0;
    public bool HeroDied => Body[HeroOffset + 0xF9] != 0;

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
