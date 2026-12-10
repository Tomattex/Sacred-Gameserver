using System.Buffers.Binary;

namespace SacredGameserver.Game;

/// <summary>
/// Monsters left to kill per world region (0x632D48, 32 entries of 64 bytes). The original's start script fills the
/// table (initRegionKill); these values were read from a running original and are the same in every mode and
/// difficulty. A kill names an area; the first region listing the area counts it. The original also marks a region
/// with fewer than 1000 left (entry +0x34, 0x476750) for something not looked into yet.
/// </summary>
public sealed class RegionKills
{
    private sealed record Region(int Index, string Name, int Count, byte[] Areas);

    private static readonly Region[] Regions =
    [
        new(1, "UI_REGION_SOUTHKERN", 7500, [1, 2, 3, 4, 5, 10, 11, 14, 13]),
        new(2, "UI_REGION_NORTHKERN", 7500, [6, 7, 8, 9, 20, 21, 22, 23, 24, 30, 31, 32, 33]),
        new(3, "UI_REGION_SUMPF", 5500, [34, 35, 36, 37, 38, 39, 42, 43]),
        new(4, "UI_REGION_WUSTE", 8500, [12, 13, 15, 16, 17, 18, 19]),
        new(5, "UI_REGION_NORD", 6500, [16, 25]),
        new(6, "UI_REGION_LAVA", 5500, [27, 28, 29, 44]),
        new(7, "UI_REGION_SHADDARNUR", 3500, [40, 41]),
        new(8, "UI_REGION_UW_UPPER", 7500, [51, 52, 53, 54, 55, 56, 57, 58]),
        new(9, "UI_REGION_UW_LOWER", 7500, [59, 60]),
    ];

    /// <summary>The world state carries the table's first ten entries (0x4D18E9).</summary>
    public const int TableEntries = 10;

    private readonly int[] _left = Regions.Select(r => r.Count).ToArray();

    /// <summary>
    /// The table's first ten entries as 0x1B2 ends with them: {u32 left, u8 index, u8 flag (under 1000 left), u16 0};
    /// entry 0 is the empty one.
    /// </summary>
    public byte[] Table()
    {
        var table = new byte[TableEntries * 8];
        for (var i = 0; i < Regions.Length && i + 1 < TableEntries; i++)
        {
            var entry = table.AsSpan((i + 1) * 8);
            BinaryPrimitives.WriteInt32LittleEndian(entry, _left[i]);
            entry[4] = (byte)Regions[i].Index;
            entry[5] = _left[i] < 1000 ? (byte)1 : (byte)0;
        }
        return table;
    }

    /// <summary>
    /// Counts a kill in <paramref name="area"/> and returns what the original broadcasts: the monsters left and the
    /// region's index. An area no region lists falls on the table's empty entry 0: (0, 0).
    /// </summary>
    public (int Left, int Index) Kill(int area)
    {
        var i = Array.FindIndex(Regions, r => r.Areas.Contains((byte)area));
        if (i < 0)
        {
            return (0, 0);
        }
        if (_left[i] > 0)
        {
            _left[i]--;
        }
        return (_left[i], Regions[i].Index);
    }
}
