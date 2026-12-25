using System.Buffers.Binary;
using SacredGameserver.Logging;

namespace SacredGameserver.Game;

/// <summary>
/// What the original knows about items from its game files: a template per type (Pak\Weapon.pak), the type table
/// (Pak\Items.pak, Items03.pak), what an item of a type may have (Bin\wpmod.bin) and the balance values (Bin\Balance.bin).
/// </summary>
public sealed class ItemData
{
    /// <summary>An item record: the item itself and each of its upgrades.</summary>
    public const int RecordSize = 130;

    private const int PakHeader = 256;
    private const int WeaponSize = 258;
    private const int WeaponBase = 0x24;
    private const int WeaponOwnBonuses = 0x23;
    private const int WeaponTemplate = 0x80;
    private const int TypeTable = 0x60100;
    private const int TypeSize = 0x80;
    private const int TypeClass = 0x2E;
    private const int GenerationSize = 0xD4;
    private const int EntrySize = 24;

    private readonly Dictionary<int, Template> _templates = [];
    private readonly Dictionary<int, Generation> _generations = [];
    private readonly byte[] _classes;
    private readonly Template? _first;

    /// <summary>The record new items of a type start from, the type it comes from, 0 for none.</summary>
    public sealed record Template(int Base, bool OwnBonuses, byte[] Record);

    /// <summary>
    /// What items of some types may have: their points at 100 percent (+0x18) and the shares of attack and defence
    /// (+0x88, +0x94), and the kinds of their first bonus.
    /// </summary>
    public sealed record Generation(int Points, int AttackShare, int DefenceShare, BonusEntry[] Bonuses);

    /// <summary>A kind of bonus: one code or a group of them, and its range.</summary>
    public readonly record struct BonusEntry(int Chance, short Attribute, uint Code, short Low, short High, int Group, int LevelsPerPoint, int LevelsPerMultiplier);

    /// <summary>A bonus code's limits: its most as a percentage and per point, the same by level, and a factor.</summary>
    public readonly record struct BonusLimits(float Percent, float PercentScale, float PerLevel, float Most, float Scale, float Factor);

    private readonly byte[] _balance;

    public ItemData(byte[] weapons, byte[] items, byte[] moreItems, byte[] modifiers, byte[] balance)
    {
        _balance = balance;
        _classes = new byte[(items.Length - TypeTable) / TypeSize];
        for (var type = 0; type < _classes.Length; type++)
        {
            // What the first file leaves out may be in the add-on's.
            var at = TypeTable + type * TypeSize + TypeClass;
            _classes[type] = items[at] != 0 || at >= moreItems.Length ? items[at] : moreItems[at];
        }
        ReadGenerations(modifiers);
        for (var at = PakHeader; at + WeaponSize <= PakHeader + BinaryPrimitives.ReadInt32LittleEndian(weapons.AsSpan(4)) * WeaponSize; at += WeaponSize)
        {
            var weapon = weapons.AsSpan(at, WeaponSize);
            var record = weapon.Slice(WeaponTemplate, RecordSize).ToArray();
            // The flag for "level worked out", which the original does for every template as it loads them.
            record[7] &= 0x7F;
            var type = BinaryPrimitives.ReadInt32LittleEndian(record);
            var origin = BinaryPrimitives.ReadInt32LittleEndian(weapon[WeaponBase..]);
            _templates[type] = new Template(origin, weapon[WeaponOwnBonuses] != 0, record);
            _first ??= _templates[type];
            if (type > 0 && type < _classes.Length && origin > 0 && origin < _classes.Length)
            {
                // A variant takes its origin's row of the type table (0x4014F4).
                _classes[type] = _classes[origin];
            }
        }
        foreach (var template in _templates.Values)
        {
            ItemCheck.SetLevel(this, template.Record);
        }
    }

    /// <summary>Reads the files from a Sacred folder; null, with a warning, if one is missing or isn't as expected.</summary>
    public static ItemData? Load(string gameDirectory)
    {
        var files = new List<byte[]>();
        foreach (var name in new[] { "Pak/Weapon.pak", "Pak/Items.pak", "Pak/Items03.pak", "Bin/wpmod.bin", "Bin/Balance.bin" })
        {
            if (GameFiles.Find(gameDirectory, name) is not { } path)
            {
                Log.Warning($"Item check off: {name} not found in {gameDirectory}");
                return null;
            }
            files.Add(File.ReadAllBytes(path));
        }
        try
        {
            return new ItemData(files[0], files[1], files[2], files[3], files[4]);
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            Log.Warning($"Item check off: the item files in {gameDirectory} can't be read ({ex.Message})");
            return null;
        }
    }

    /// <summary>wpmod.bin: u32 n, then per record 0xD4 bytes with up to five types and their number, u32 m, m entries.</summary>
    private void ReadGenerations(ReadOnlySpan<byte> file)
    {
        var count = BinaryPrimitives.ReadInt32LittleEndian(file);
        var at = 4;
        for (var i = 0; i < count; i++)
        {
            var head = file.Slice(at, GenerationSize);
            var entries = new BonusEntry[BinaryPrimitives.ReadInt32LittleEndian(file[(at + GenerationSize)..])];
            at += GenerationSize + 4;
            foreach (ref var entry in entries.AsSpan())
            {
                var e = file.Slice(at, EntrySize);
                entry = new BonusEntry(
                    BinaryPrimitives.ReadInt16LittleEndian(e), BinaryPrimitives.ReadInt16LittleEndian(e[2..]),
                    BinaryPrimitives.ReadUInt32LittleEndian(e[4..]), BinaryPrimitives.ReadInt16LittleEndian(e[8..]),
                    BinaryPrimitives.ReadInt16LittleEndian(e[10..]), BinaryPrimitives.ReadInt32LittleEndian(e[12..]),
                    BinaryPrimitives.ReadInt32LittleEndian(e[16..]), BinaryPrimitives.ReadInt32LittleEndian(e[20..]));
                at += EntrySize;
            }
            var generation = new Generation(
                BinaryPrimitives.ReadInt32LittleEndian(head[0x18..]), BinaryPrimitives.ReadInt32LittleEndian(head[0x88..]),
                BinaryPrimitives.ReadInt32LittleEndian(head[0x94..]), entries);
            for (var t = 0; t < BinaryPrimitives.ReadInt32LittleEndian(head[0x14..]); t++)
            {
                _generations.TryAdd(BinaryPrimitives.ReadInt32LittleEndian(head[(4 * t)..]), generation);
            }
        }
    }

    /// <summary>Whether the type has a template of its own.</summary>
    public bool IsKnown(int type) => _templates.ContainsKey(type);

    /// <summary>
    /// A type's template. The original takes the first one for a type without any, and so does this: a few variants
    /// come from a type that has none.
    /// </summary>
    public Template TemplateOf(int type) => _templates.GetValueOrDefault(type) ?? _first!;

    /// <summary>A type's class (type record +0x2E), 0 for an unknown type.</summary>
    public int ClassOf(int type) => type > 0 && type < _classes.Length ? _classes[type] : 0;

    /// <summary>The types 2000..2999 and 6500..7999 are variants of others.</summary>
    public static bool IsVariant(int type) => type is >= 2000 and <= 2999 or >= 6500 and <= 7999;

    /// <summary>The type a variant comes from, through up to six steps.</summary>
    public int BaseOf(int type)
    {
        for (var i = 0; i < 6 && IsVariant(type); i++)
        {
            type = TemplateOf(type).Base;
        }
        return type;
    }

    /// <summary>What items of the type may have (0x405540), null for variants and types without any.</summary>
    public Generation? GenerationOf(int type)
    {
        if (type is > 2000 and < 2999 or > 6500 and < 7999)
        {
            type = TemplateOf(type).Base;
            if (IsVariant(type))
            {
                return null;
            }
        }
        return _generations.GetValueOrDefault(type);
    }

    // Balance.bin is loaded at 0x5D9D6C.
    private float Balance(int offset) => BinaryPrimitives.ReadSingleLittleEndian(_balance.AsSpan(offset));

    /// <summary>An item's strength at level 0 and what a hundred levels add to it, both in percent (0x5D9F6C, 0x5D9F70).</summary>
    public float StrengthAtStart => Balance(0x200);
    public float StrengthAtHundred => Balance(0x204);

    /// <summary>The share of an item's level its wearer needs (0x5DAE8C).</summary>
    public float RequiredShare => Balance(0x1120);

    /// <summary>What a bonus for some classes only counts for, by its attribute (0x45F900's callers, 0x5DA740).</summary>
    public float AttributeFactor(ushort attribute)
    {
        var factor = (attribute & 0xF00) != 0 ? Balance(0x9DC) : 1f;
        return (attribute & 0xFF) switch
        {
            0 => factor,
            1 => (float)((double)Balance(0x9D8) * factor),
            _ => (float)((double)Balance(0x9D4) * factor),
        };
    }

    /// <summary>The limits of a bonus code (0x45F900).</summary>
    public BonusLimits LimitsOf(int code)
    {
        var at = code switch
        {
            < 200 => 0x1070,
            > 999 => 0x1088,
            >= 600 and < 800 => 0x10A0,
            >= 800 and < 870 => 0x9E0 + 24 * (code - 800),
            _ => 0x10B8,
        };
        return new BonusLimits(Balance(at), Balance(at + 4), Balance(at + 8), Balance(at + 12), Balance(at + 16), Balance(at + 20));
    }

    /// <summary>The bonus codes of a group (0x45F960, 0x460E50), empty for an unknown one.</summary>
    public static int[] CodesOf(int group) => BonusGroups.GetValueOrDefault(group) ?? [];

    private static readonly Dictionary<int, int[]> BonusGroups = new()
    {
        [1] = [601, 613, 624, 611, 626, 619, 600, 614, 616, 615, 617, 625, 618, 627, 604, 605, 623, 606, 603, 602,
            612, 609, 610, 607, 608, 622, 621, 620],
        [2] = [601, 624, 622],
        [3] = [609, 610, 607, 608],
        [4] = [604, 605, 623, 606, 603, 602, 612],
        [5] = [621, 620],
        [6] = [601, 624, 609, 610, 607, 608],
        [7] = [613, 611, 614, 616, 615, 617],
        [8] = [601, 626, 625, 612, 607, 622],
        [9] = [601, 624, 606, 613, 618, 607],
        [10] = [601, 624, 605, 613, 600, 609],
        [11] = [601, 624, 619, 627, 610, 608],
        [12] = [601],
        [13] = [601],
        [14] = [36, 38, 39, 40, 41, 42, 37, 3, 1019, 21, 20, 19, 17, 18, 15, 13, 22, 5, 24, 23, 11, 2, 25, 16, 26,
            28, 29, 1, 33, 27, 34, 35, 4, 7, 30, 31, 32],
        [15] = [1001, 1002, 1000, 1009],
        [16] = [1003, 1013, 1012, 1010, 1014, 1015, 1016, 1001, 1002, 1000, 1009],
        [17] = [1019, 21, 20, 19, 17, 18, 15, 13, 22],
        [18] = [1001, 1002, 1009, 1020, 1054, 1017, 1069, 1018],
        [19] = [36, 38, 39, 40, 41, 42, 37, 3],
        [20] = [1006, 1007, 1008, 1004, 1005, 1000, 1001, 1002],
        [21] = [1042, 1043, 1044, 1045, 1046, 1068, 1065, 1066, 1067],
        [22] = [1051, 1052, 1053, 1048, 1049, 1047, 1050],
        [23] = [1030, 1031, 1033, 1032, 1034, 1035, 1036, 1037],
        [24] = [1022, 1024, 1026, 1028, 1025, 1027, 1029, 1000, 1001, 1002, 1009],
        [25] = [5, 24, 23, 11, 2, 25, 16, 26, 28, 29, 1, 33, 27, 34, 35, 4, 7, 30, 31, 32],
        [26] = [5, 24, 23, 11],
        [27] = [2, 25, 16, 26],
        [28] = [27, 34, 35, 4],
        [29] = [28, 29, 1, 33],
        [30] = [7, 30, 31, 32],
        [31] = [1078, 1079, 1080, 1082, 1083, 1084, 1089],
        [32] = [1087, 1086, 1085, 55, 56, 57, 58, 59],
        [33] = [1094, 1097, 1098, 1099, 1100],
        [34] = [60, 62, 63, 64, 65, 66, 67],
    };
}
