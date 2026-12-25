using System.Buffers.Binary;

namespace SacredGameserver.Game;

/// <summary>
/// A hero's inventory as its savegame chunk holds it (serializer 0x45B500, the same bytes 0x122 uploads), kept up
/// to date from the client's messages the way the original's copy is (0x13F, 0x13E, ...):
/// <code>
/// +0x000 u16 id, u16 flags, u16, u16, u16 width, u16 height
/// +0x00C 0x400 bytes
/// +0x40C the grid: 256 cells of 12 bytes; an item's top-left cell is {u32 ref, u8 1, u8 w, u8 h, u8 0, u32 type},
///        the other cells it covers {u32 0, u8 1, u8 x, u8 y, u8 0, u32 0} with the top-left cell's position
/// +0x100C 5 weapon sets x 2 hands of 12 bytes {u32 item ref, 8 bytes the client recomputes}
/// +0x1084 10 entries of 20 bytes (per weapon set and hand)
/// +0x114C u16[2] (0x130; [0] the active weapon set), u32
/// +0x1154 u32 n, n quest items {u32, u32}; u32 m, m scrolls {u32}
/// </code>
/// </summary>
public sealed class Inventory
{
    private const int Grid = 0x40C;
    private const int CellSize = 12;
    private const int Cells = 256;
    private const int WeaponSets = 0x100C;
    private const int Spells = 0x1084;
    private const int Values = 0x114C;
    private const int Lists = 0x1154;
    private const ushort Changed = 0x10;

    private const int DefaultWidth = 20;
    private const int DefaultHeight = 8;

    private byte[] _data;

    public Inventory(byte[] data)
    {
        _data = data;
    }

    public byte[] Data => _data;

    /// <summary>The empty inventory the original starts every slot with (0x45CA20).</summary>
    public static Inventory Empty(int id)
    {
        var data = new byte[Lists + 8];
        BinaryPrimitives.WriteUInt16LittleEndian(data, (ushort)id);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(8), DefaultWidth);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10), DefaultHeight);
        return new Inventory(data);
    }

    /// <summary>An uploaded inventory (0x122); null if it is cut short or its grid has more than the 256 cells.</summary>
    public static Inventory? Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < Lists + 8)
        {
            return null;
        }
        var inventory = new Inventory(data.ToArray());
        return inventory.Width * inventory.Height is > 0 and <= Cells ? inventory : null;
    }

    private int Width => BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(8));
    private int Height => BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(10));
    private ushort Flags
    {
        get => BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(2));
        set => BinaryPrimitives.WriteUInt16LittleEndian(_data.AsSpan(2), value);
    }

    private Span<byte> Cell(int index) => _data.AsSpan(Grid + CellSize * index, CellSize);

    /// <summary>The items of the grid, by their top-left cell, row by row.</summary>
    public List<int> Items()
    {
        var items = new List<int>();
        for (var i = 0; i < Math.Min(Width * Height, Cells); i++)
        {
            var reference = BinaryPrimitives.ReadInt32LittleEndian(Cell(i));
            if (reference != 0)
            {
                items.Add(reference);
            }
        }
        return items;
    }

    /// <summary>The type of an item in the grid, null if it isn't there.</summary>
    public uint? TypeOf(int reference)
    {
        for (var i = 0; i < Cells; i++)
        {
            if (BinaryPrimitives.ReadInt32LittleEndian(Cell(i)) == reference)
            {
                return BinaryPrimitives.ReadUInt32LittleEndian(Cell(i)[8..]);
            }
        }
        return null;
    }

    /// <summary>The item refs of the weapon sets, set by set, left hand first.</summary>
    public int[] WeaponSetItems()
    {
        var refs = new int[10];
        for (var i = 0; i < refs.Length; i++)
        {
            refs[i] = BinaryPrimitives.ReadInt32LittleEndian(_data.AsSpan(WeaponSets + 12 * i));
        }
        return refs;
    }

    public void SetFlags(ushort flags) => Flags = flags;

    /// <summary>
    /// Whether the items all fit at once (0x45C010): each in turn takes the first free place, column by column
    /// (0x459BD0), up to the first that finds none. The grid stays as it was. <paramref name="fitted"/> gets the
    /// items that found a place.
    /// </summary>
    public bool Fits(IEnumerable<(int Reference, uint Type)> items, List<int> fitted)
    {
        var data = (byte[])_data.Clone();
        try
        {
            foreach (var (reference, type) in items)
            {
                var (w, h) = ItemSizes.Of(type);
                if (FindFree(w, h) is not { } position)
                {
                    return false;
                }
                Place(position, reference, type);
                fitted.Add(reference);
            }
            return true;
        }
        finally
        {
            _data = data;
        }
    }

    private int? FindFree(int w, int h)
    {
        for (var x = 0; x < Width; x++)
        {
            for (var y = 0; y < Height; y++)
            {
                if (IsFree(x, y, w, h))
                {
                    return y * Width + x;
                }
            }
        }
        return null;
    }

    private bool IsFree(int x0, int y0, int w, int h)
    {
        if (x0 + w > Width || y0 + h > Height)
        {
            return false;
        }
        for (var y = y0; y < y0 + h; y++)
        {
            for (var x = x0; x < x0 + w; x++)
            {
                if ((Cell(y * Width + x)[4] & 1) != 0)
                {
                    return false;
                }
            }
        }
        return true;
    }

    /// <summary>0x13F: the item goes to the cell (0x4594B0) if all the cells it covers are free.</summary>
    public bool Place(int position, int reference, uint type)
    {
        var (w, h) = ItemSizes.Of(type);
        if (position is < 0 or >= Cells || !IsFree(position % Width, position / Width, w, h))
        {
            return false;
        }
        var x0 = position % Width;
        var y0 = position / Width;
        Flags |= Changed;
        for (var y = y0; y < y0 + h; y++)
        {
            for (var x = x0; x < x0 + w; x++)
            {
                var c = Cell(y * Width + x);
                c[4] |= 1;
                if (x == x0 && y == y0)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(c, reference);
                    c[5] = (byte)w;
                    c[6] = (byte)h;
                    BinaryPrimitives.WriteUInt16LittleEndian(c[8..], (ushort)type);
                }
                else
                {
                    c[5] = (byte)x0;
                    c[6] = (byte)y0;
                }
            }
        }
        return true;
    }

    /// <summary>An item leaves the grid wherever it is (0x459830).</summary>
    public void RemoveItem(int reference)
    {
        for (var i = 0; reference != 0 && i < Width * Height; i++)
        {
            if (BinaryPrimitives.ReadInt32LittleEndian(Cell(i)) == reference)
            {
                Remove(i);
                return;
            }
        }
    }

    /// <summary>0x13E: the item covering the cell leaves the grid (0x459790). Returns its ref, 0 for none.</summary>
    public int Remove(int position)
    {
        if (position is < 0 or >= Cells || Width == 0)
        {
            return 0;
        }
        Flags |= Changed;
        var c = Cell(position);
        var anchor = BinaryPrimitives.ReadInt32LittleEndian(c) == 0 && (c[4] & 1) != 0 ? c[6] * Width + c[5] : position;
        if (anchor >= Cells)
        {
            return 0;
        }
        var a = Cell(anchor);
        var reference = BinaryPrimitives.ReadInt32LittleEndian(a);
        int w = a[5], h = a[6];
        var x0 = anchor % Width;
        var y0 = anchor / Width;
        for (var y = y0; y < Math.Min(y0 + h, Height); y++)
        {
            for (var x = x0; x < Math.Min(x0 + w, Width); x++)
            {
                Cell(y * Width + x).Clear();
            }
        }
        return reference;
    }

    /// <summary>0x12B / 0x12C: the item of a weapon set's hand (0 left, 1 right).</summary>
    public void SetWeapon(int set, int hand, int reference)
    {
        if (set is >= 0 and < 5)
        {
            BinaryPrimitives.WriteInt32LittleEndian(_data.AsSpan(WeaponSets + 24 * set + 12 * Math.Min(hand, 1)), reference);
        }
    }

    /// <summary>0x129 {i, u16 a, u16 b, 16 bytes} / 0x12A {i} (clear): an entry of the weapon sets' table.</summary>
    public void SetSpell(int index, ReadOnlySpan<byte> entry)
    {
        var e = 2 * index + ((Flags >> 1) & 1);
        if (e is >= 0 and < 10)
        {
            entry.CopyTo(_data.AsSpan(Spells + 20 * e, 20));
        }
    }

    /// <summary>0x130 {value, index}: a u16 of the inventory (+0xD58 in memory; index 0 the active weapon set).</summary>
    public void SetValue(int index, ushort value)
    {
        // In memory the array runs on into the block the chunk keeps at +0x0C.
        if (index is < 0 or >= 2 + 0x200)
        {
            return;
        }
        var offset = index < 2 ? Values + 2 * index : 0x0C + 2 * (index - 2);
        BinaryPrimitives.WriteUInt16LittleEndian(_data.AsSpan(offset), value);
    }

    /// <summary>0x145: a quest item, unless one with that key, or one whose second value is 0, is there (0x458490).</summary>
    public void AddQuestItem(uint key, uint value)
    {
        var (quests, scrolls) = ReadLists();
        if (quests.Any(q => q.Key == key || q.Value == 0))
        {
            return;
        }
        quests.Add((key, value));
        WriteLists(quests, scrolls);
    }

    /// <summary>0x144: a scroll, unless it is there (0x45B1F0).</summary>
    public void AddScroll(uint scroll)
    {
        var (quests, scrolls) = ReadLists();
        if (scrolls.Contains(scroll))
        {
            return;
        }
        scrolls.Add(scroll);
        WriteLists(quests, scrolls);
    }

    private (List<(uint Key, uint Value)>, List<uint>) ReadLists()
    {
        var s = _data.AsSpan(Lists);
        var n = BinaryPrimitives.ReadInt32LittleEndian(s);
        var quests = new List<(uint, uint)>();
        for (var i = 0; i < n; i++)
        {
            quests.Add((BinaryPrimitives.ReadUInt32LittleEndian(s[(4 + 8 * i)..]), BinaryPrimitives.ReadUInt32LittleEndian(s[(8 + 8 * i)..])));
        }
        s = s[(4 + 8 * n)..];
        var m = BinaryPrimitives.ReadInt32LittleEndian(s);
        var scrolls = new List<uint>();
        for (var i = 0; i < m; i++)
        {
            scrolls.Add(BinaryPrimitives.ReadUInt32LittleEndian(s[(4 + 4 * i)..]));
        }
        return (quests, scrolls);
    }

    private void WriteLists(List<(uint Key, uint Value)> quests, List<uint> scrolls)
    {
        var data = new byte[Lists + 8 + 8 * quests.Count + 4 * scrolls.Count];
        _data.AsSpan(0, Lists).CopyTo(data);
        var s = data.AsSpan(Lists);
        BinaryPrimitives.WriteInt32LittleEndian(s, quests.Count);
        for (var i = 0; i < quests.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(s[(4 + 8 * i)..], quests[i].Key);
            BinaryPrimitives.WriteUInt32LittleEndian(s[(8 + 8 * i)..], quests[i].Value);
        }
        s = s[(4 + 8 * quests.Count)..];
        BinaryPrimitives.WriteInt32LittleEndian(s, scrolls.Count);
        for (var i = 0; i < scrolls.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(s[(4 + 4 * i)..], scrolls[i]);
        }
        _data = data;
    }
}

/// <summary>
/// How many grid cells an item of a type covers (0x404470): its Weapon.pak record's +0x1C / +0x1D, else a size by
/// type class; 1 x 1 for the rest. Computed for every type of the vanilla game data and the original's type table.
/// </summary>
public static class ItemSizes
{
    // Runs {u16 first type, u16 last type, u8 width, u8 height} of the types that aren't 1 x 1.
    private static readonly (ushort First, ushort Last, byte Width, byte Height)[] Runs = Load();

    public static (int Width, int Height) Of(uint type)
    {
        int lo = 0, hi = Runs.Length - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (type < Runs[mid].First)
            {
                hi = mid - 1;
            }
            else if (type > Runs[mid].Last)
            {
                lo = mid + 1;
            }
            else
            {
                return (Runs[mid].Width, Runs[mid].Height);
            }
        }
        return (1, 1);
    }

    private static (ushort, ushort, byte, byte)[] Load()
    {
        using var stream = typeof(ItemSizes).Assembly.GetManifestResourceStream("ItemSizes.bin")
            ?? throw new InvalidOperationException("ItemSizes.bin is missing");
        var data = new byte[stream.Length];
        stream.ReadExactly(data);
        var runs = new (ushort, ushort, byte, byte)[data.Length / 6];
        for (var i = 0; i < runs.Length; i++)
        {
            var r = data.AsSpan(i * 6);
            runs[i] = (BinaryPrimitives.ReadUInt16LittleEndian(r), BinaryPrimitives.ReadUInt16LittleEndian(r[2..]), r[4], r[5]);
        }
        return runs;
    }
}
