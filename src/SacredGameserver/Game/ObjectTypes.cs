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

    // The types of class 12 (cObjectFX, the effects) and 27 (cArrow3D); class 34 (cObjectFRZ) has none.
    private static readonly (uint First, uint Last)[] EffectsAndArrows =
        [(768, 924), (939, 939), (1004, 1023), (1150, 1181), (3068, 3071), (3074, 3079)];

    /// <summary>Effects and arrows, whose classes read no cObject3D data (their deserializers skip 0x418E30).</summary>
    public static bool IsEffectOrArrow(uint type) => EffectsAndArrows.Any(r => type >= r.First && type <= r.Last);

    /// <summary>The heroes, creatures of kind 1 (0x402120; read from a running original).</summary>
    public static bool IsHero(uint type) => type is >= 1 and <= 9;

    /// <summary>The horses, creatures of kind 4 (0x4021C0; read from a running original).</summary>
    public static bool IsHorse(uint type) => type is 201 or 261 or >= 550 and <= 558;
}
