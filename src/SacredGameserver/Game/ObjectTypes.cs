namespace SacredGameserver.Game;

/// <summary>
/// What the original knows about object types from its type table (0x7E60 records of 0x80 bytes, class at +0x2E,
/// filled from the game data at start; read from a running original).
/// </summary>
public static class ObjectTypes
{
    // The types of class 3, the creatures (the heroes 1..9 among them): the original builds a cCreature for them.
    private static readonly (uint First, uint Last)[] Creatures =
    [
        (1, 9), (32, 109), (112, 137), (140, 146), (163, 167), (170, 368), (512, 516), (520, 528), (530, 533),
        (536, 538), (540, 541), (543, 545), (550, 558), (560, 563), (565, 601), (640, 663), (665, 714), (1249, 1249),
        (1879, 1879), (6114, 6114),
    ];

    public static bool IsCreature(uint type) => Creatures.Any(r => type >= r.First && type <= r.Last);

    // The types of the item classes (5..9, 13..25, 28, 29, 33) without the type record's flag 0x400000 (0x402FD0).
    private static readonly (uint First, uint Last)[] Items =
    [
        (1200, 1248), (1250, 1279), (1300, 1334), (1345, 1396), (1398, 1431), (1700, 1700), (1711, 1812),
        (1814, 1858), (1861, 1878), (1880, 1890), (1892, 1897), (1899, 2162), (2164, 2178), (2181, 3034),
        (3072, 3073), (3080, 3096), (3100, 3143), (3145, 3195), (3197, 3210), (3212, 3238), (3240, 3243),
        (3245, 3556), (3559, 3591), (3594, 3594), (3596, 3664), (3750, 3885), (3887, 3892), (3894, 3904),
        (3965, 3994), (3999, 4020), (4024, 4044), (4050, 4105), (4125, 4137), (4150, 4162), (4175, 4180),
        (4200, 4209), (4211, 4224), (4231, 4243), (4250, 4257), (4275, 4304), (4608, 4639), (4700, 4708),
        (4710, 4720), (4722, 4727), (4729, 4739), (4741, 4746), (4748, 4758), (4760, 4777), (4779, 4796),
        (4798, 4803), (4805, 4813), (4815, 4818), (4820, 4827), (4864, 4946), (4970, 4992), (5056, 5064),
        (5100, 5106), (5108, 5112), (5120, 5135), (5137, 5146), (5150, 5172), (5199, 5199), (5375, 5387),
        (5390, 5420), (5553, 5573), (5576, 5587), (5592, 5598), (5600, 5600), (5602, 5602), (5604, 5604),
        (5606, 5606), (5609, 5646), (5767, 5782), (6000, 6092), (6094, 6094), (6100, 6113), (6500, 7547),
        (7550, 7821), (7900, 7909), (7911, 7927), (7968, 7971), (7974, 7999),
    ];

    /// <summary>Whether an inventory takes objects of the type: the items but for 3857..3862 (0x403080).</summary>
    public static bool IsInventoryItem(uint type) =>
        type is not (>= 3857 and <= 3862) && Items.Any(r => type >= r.First && type <= r.Last);

    // The types of class 4, the chests (cChest3D).
    private static readonly (uint First, uint Last)[] Chests =
        [(1335, 1344), (1397, 1397), (5136, 5136), (5192, 5198), (5200, 5220), (5222, 5227), (6093, 6093)];

    public static bool IsChest(uint type) => Chests.Any(r => type >= r.First && type <= r.Last);

    /// <summary>
    /// The name hash the objects of a cObject3D type go by when they have none of their own (type record +0x20,
    /// 0x403F20; read from a running original): the type itself but for a few, none for class 26 (8000..8047).
    /// </summary>
    public static uint DefaultName(uint type) => type switch
    {
        0 or >= 0x7E60 => 0,
        7 => 6,
        351 => 251,
        352 => 252,
        545 => 543,
        565 => 564,
        566 => 565,
        707 => 6115,
        >= 8000 and <= 8005 or >= 8010 and <= 8015 or >= 8020 and <= 8025 or >= 8030 and <= 8047 => 0,
        _ => type,
    };

    // The types of classes 9, 16 and 28 (potions, upgrades and the like).
    private static readonly (uint First, uint Last)[] Unmoved =
    [
        (3904, 3904), (3999, 3999), (4097, 4105), (4125, 4137), (4150, 4162), (4175, 4180), (4200, 4209),
        (4211, 4224), (4231, 4243), (4250, 4257), (4275, 4304), (4613, 4639), (5056, 5064), (5137, 5146),
        (5168, 5172), (5375, 5387), (5390, 5420), (5553, 5573), (5576, 5587), (5592, 5598), (5600, 5600),
        (5602, 5602), (5604, 5604), (5606, 5606), (5609, 5631), (5634, 5646), (5767, 5782), (6081, 6081),
        (6094, 6094),
    ];

    /// <summary>
    /// Whether an object flies and lands where 0x13C and 0x146 say. The classes above have message handlers of their
    /// own (0x4204D0, 0x420960, 0x420DE0) that don't know these events, and so do effects and arrows.
    /// </summary>
    public static bool CanFly(uint type) =>
        !IsEffectOrArrow(type) && !Unmoved.Any(r => type >= r.First && type <= r.Last);

    // The types of class 12 (cObjectFX, the effects) and 27 (cArrow3D); class 34 (cObjectFRZ) has none.
    private static readonly (uint First, uint Last)[] EffectsAndArrows =
        [(768, 924), (939, 939), (1004, 1023), (1150, 1181), (3068, 3071), (3074, 3079)];

    /// <summary>Effects and arrows, whose classes read no cObject3D data (their deserializers skip 0x418E30).</summary>
    public static bool IsEffectOrArrow(uint type) => EffectsAndArrows.Any(r => type >= r.First && type <= r.Last);

    /// <summary>The heroes, creatures of kind 1 (0x402120; read from a running original).</summary>
    public static bool IsHero(uint type) => type is >= 1 and <= 9;

    /// <summary>The horses, creatures of kind 4 (0x4021C0; read from a running original).</summary>
    public static bool IsHorse(uint type) => type is 201 or 261 or >= 550 and <= 558;

    /// <summary>What a hero of the type has on in a slot when it wears nothing else there (0x402050), 0 for nothing.</summary>
    public static uint Underwear(uint hero, int slot) => (hero, slot) switch
    {
        (1, 0) => 4007,
        (2, 2) => 4054,
        (3, 0) => 3219,
        (6, 0) => 4028,
        (8, 0) => 3018,
        _ => 0,
    };

    /// <summary>A horse's six base attributes, bytes +0xC..+0x11 of its Creature.pak record (0x409B40).</summary>
    public static byte[]? HorseAttributes(uint type) => type switch
    {
        201 => [25, 25, 25, 16, 10, 15],
        261 => [21, 25, 22, 16, 0, 20],
        550 or 553 => [12, 10, 18, 12, 0, 5],
        551 => [13, 12, 17, 12, 0, 5],
        552 => [12, 11, 18, 12, 0, 6],
        554 => [13, 9, 18, 13, 0, 5],
        555 => [11, 10, 18, 16, 0, 4],
        556 => [13, 10, 18, 13, 0, 5],
        557 => [10, 20, 15, 20, 0, 10],
        558 => [10, 10, 18, 11, 0, 5],
        _ => null,
    };
}
