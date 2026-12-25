using System.Buffers.Binary;

namespace SacredGameserver.Game;

/// <summary>
/// The hero chunk of a savegame (0xC7, unpacked), kept current from the hero's object messages. A savegame stores
/// the hero with the save serializer (vfunc +0x1C: cCreature 0x435CF0, cObject3D 0x418AC0, cObject 0x417810,
/// cCreatureHero 0x445980); the network carries a different, smaller layout (vfunc +0x20). The record starts from
/// the hero of the savegame the lobby sent and takes every field the network carries from the hero's messages; the
/// rest stays as it was saved. Fields are named after their offset in the original's objects: o. cObject, o3.
/// cObject3D, c. cCreature, h. cCreatureHero.
/// </summary>
public sealed class HeroRecord
{
    /// <summary>In a savegame the hero is always object 1 and owns everything, whatever slot it was played in.</summary>
    public const byte SavedSlot = 1;

    private const uint ObjectMagic = 0xFEEDF00D;

    /// <summary>The enemy-spotted block (0x5CBEA0) saved after a hero with creature +0x200 bit 0x40.</summary>
    private const int EnemyBlockSize = 0x1B8;
    private const uint EnemiesSpotted = 0x40;

    /// <summary>The hero chunk starts with the position again: u32 sector, x, y, layer.</summary>
    private const int LeadingPosition = 16;

    // A creature's save without anything in its lists, and where its markers are.
    private const int EmptyCreatureSize = 1225;
    private const int CreatureMarker = 247;
    private const int SheetMarker = 945;

    /// <summary>Six u16, creature +0x3F2, in the sheet's block from +0x3B0.</summary>
    private const int BaseAttributes = 0x42;

    private const uint Walking = 0x02000000;
    private const uint InCombat = 0x8000;

    private static readonly (string Name, int Size)[] ObjectFields =
    [
        ("ref", 4), ("type", 4), ("flags", 4), ("sector", 2), ("x", 4), ("y", 4), ("layer", 1),
    ];

    // Creature members the network carries one by one; the save writes +0x1F0..+0x2EC as one block.
    private static readonly (int Offset, int Size)[] CreatureScalars =
    [
        (0x1F0, 4), (0x1F4, 4), (0x1F8, 4), (0x1FC, 1), (0x1FD, 1), (0x1FE, 2), (0x200, 4), (0x245, 4), (0x249, 4),
        (0x24D, 4), (0x251, 4), (0x255, 4), (0x259, 4), (0x25F, 2), (0x261, 2), (0x2B6, 1), (0x2B7, 2), (0x2B9, 16),
        (0x2C9, 4),
    ];

    private List<string> _order = [];
    private Dictionary<string, byte[]> _fields = [];
    private byte[]? _enemies;
    private bool _walking;

    private HeroRecord()
    {
    }

    /// <summary>Reads the hero chunk of a savegame; null if its layout is not the one known here.</summary>
    public static HeroRecord? Parse(ReadOnlySpan<byte> chunk)
    {
        var hero = new HeroRecord();
        var r = new Reader(chunk, hero);
        try
        {
            r.Take("pre.sector", 4);
            r.Take("pre.x", 4);
            r.Take("pre.y", 4);
            r.Take("pre.layer", 4);
            r.Take("o.magic", 4);
            r.Take("o.+8", 1);
            r.Take("o.+9", 1);
            r.Take("o.+4", 4);
            foreach (var (name, size) in ObjectFields)
            {
                r.Take("o." + name, size);
            }
            foreach (var (name, size) in new[] { ("+28", 4), ("+2C", 4), ("+30", 4), ("+34", 4), ("+38", 1), ("+39", 1), ("+3C", 4) })
            {
                r.Take("o." + name, size);
            }
            foreach (var name in new[] { "+64", "+F0", "+60", "+68", "+6C", "+5C" })
            {
                r.Take("o3." + name, 4);
            }
            foreach (var name in new[] { "+70", "+B4", "+C0", "+CC", "+D8", "+E4" })
            {
                r.Take("o3." + name, 12);
            }
            r.Take("o3.+94", 2);
            r.Take("o3.+96", 2);
            r.Take("o3.+B0", 4);
            r.Take("o3.animation", 88);
            r.Take("c.magic", 4);
            r.Take("c.+FC", 0x54);
            r.Take("c.+150", 0x54);
            r.Take("c.+1A4", 0x4C);
            r.Take("c.+1F0", 0xFD);
            r.Take("c.+2ED", 0xAD);
            r.Take("c.+570", 4);
            r.Take("c.+574", 2);
            r.Take("c.+578", 4);
            r.Take("c.zero", 14);
            r.Take("h.magic", 4);
            r.Take("h.+128", 0x18);
            r.Take("h.+8", 0xEE);
            r.Take("h.v102", 22 * r.Count16("h.n102"));
            r.Take("h.v10E", 38 * r.Count16("h.n10E"));
            r.Take("h.v11A", 28 * r.Count16("h.n11A"));
            r.Take("c.v39C", 9 * r.Count32("c.n39C"));
            r.Take("c.v588", 0x44 * r.Count32("c.n588"));
            if ((hero.U32("c.+1F0", 0x10) & EnemiesSpotted) != 0)
            {
                hero._enemies = chunk.Slice(r.Offset, EnemyBlockSize + 4).ToArray();
                r.Skip(EnemyBlockSize + 4);
            }
            return r.Offset == chunk.Length ? hero : null;
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>
    /// Another creature's network data (from 0xFEEDF00D) in save format, null if it isn't a creature. The layout is the
    /// hero's without the position in front. The network doesn't carry a mount's base attributes, and the game takes
    /// them from the save to work out the rest of its sheet, health included; the animation state is left empty.
    /// </summary>
    public static byte[]? CreatureToSave(ReadOnlySpan<byte> data)
    {
        var empty = new byte[LeadingPosition + EmptyCreatureSize];
        var c = empty.AsSpan(LeadingPosition);
        BinaryPrimitives.WriteUInt32LittleEndian(c, ObjectMagic);
        // Update-manager registration, as in every creature the game saved.
        c[4] = 1;
        c[5] = 1;
        c[6] = 0x32;
        BinaryPrimitives.WriteUInt32LittleEndian(c[CreatureMarker..], 0xC0DEF00D);
        BinaryPrimitives.WriteUInt32LittleEndian(c[SheetMarker..], 0xDEADBEEF);
        try
        {
            if (Parse(empty) is not { } creature || !creature.FullUpdate(data))
            {
                return null;
            }
            var type = creature.U32("o.type", 0);
            creature.SetU32("h.+8", 0, type);
            if (ObjectTypes.HorseAttributes(type) is { } attributes)
            {
                for (var i = 0; i < attributes.Length; i++)
                {
                    creature.Put("h.+8", BaseAttributes + 2 * i, [attributes[i], 0]);
                }
            }
            creature._fields["o.+39"] = [SavedSlot];
            if (creature.Mount != 0)
            {
                // A mount's +0x570 is its rider.
                creature.SetU32("c.+570", 0, SavedSlot);
            }
            // How it sways while it stands, +0x204, and +0x210, as the constructor sets them (0x4305BA, 0x4304C8).
            creature.Put("c.+1F0", 0x14, BitConverter.GetBytes(5f));
            creature.Put("c.+1F0", 0x20, BitConverter.GetBytes(1f));
            return creature.Write()[LeadingPosition..];
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>
    /// Takes a client's message about its hero: full updates (0x169, 0x16C, 0x16E, 0x16F), partial ones (0x11A
    /// creature, 0x11B hero: experience, level, gold, skills, combat arts, assigned and unspent attribute and skill
    /// points), equipment (0x11E, 0x11D), movement (0x161, 0x162, 0x163) and 0x17F (enemies spotted). Returns false for a body that doesn't
    /// have the expected layout. The attributes themselves never go over the network: the client recomputes them
    /// from class, level and assigned points when it loads the hero (0x585EB0).
    /// </summary>
    public bool Apply(ushort type, ReadOnlySpan<byte> body)
    {
        var next = Clone();
        try
        {
            if (!next.ApplyTo(type, body))
            {
                return false;
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
        _fields = next._fields;
        _enemies = next._enemies;
        _walking = next._walking;
        return true;
    }

    private bool ApplyTo(ushort type, ReadOnlySpan<byte> body)
    {
        switch (type)
        {
            case 0x169 or 0x16F:
                if (!FullUpdate(body[24..]))
                {
                    return false;
                }
                Position(body[8..]);
                _walking = false;
                return true;
            case 0x16C or 0x16E:
                return FullUpdate(body[8..]);
            case 0x11B:
                var hero = new Cursor(body[12..]);
                HeroPart(ref hero);
                return true;
            case 0x11A:
                var creature = new Cursor(body[12..]);
                Scalars(ref creature);
                return true;
            case 0x163:
            {
                var d = body[24..];
                Put("c.+1F0", 8, d[4..8]);
                Put("c.+1F0", 0x10, d[8..12]);
                Put("c.+2ED", 0, d.Slice(12, 0xAD));
                Position(body[8..]);
                _walking = true;
                return true;
            }
            case 0x161:
            {
                var d = body[24..];
                Put("c.+1F0", 8, d[4..8]);
                Put("c.+1F0", 0x10, d[8..12]);
                Put("c.+2ED", 0x80, d[12..20]);
                var points = BinaryPrimitives.ReadInt32LittleEndian(d[16..]);
                Put("c.+2ED", 0, d.Slice(20, 8 * points));
                Position(body[8..]);
                _walking = true;
                return true;
            }
            case 0x162:
                Position(body[4..]);
                if (_walking)
                {
                    // The hero stopped: its path is [here, here] with no points left, and it no longer walks.
                    Span<byte> path = stackalloc byte[16];
                    body.Slice(4, 8).CopyTo(path);
                    body.Slice(4, 8).CopyTo(path[8..]);
                    Put("c.+2ED", 0, path);
                    Put("c.+2ED", 0x84, [0, 0, 0, 0]);
                    SetU32("c.+1F0", 0x10, U32("c.+1F0", 0x10) & ~Walking);
                    _walking = false;
                }
                return true;
            case 0x11E or 0x11D:
            {
                // {u32 creature, u32 slot, u32 item}: equipped (0x43AEB0) / taken off (0x43B4D0).
                var slot = BinaryPrimitives.ReadInt32LittleEndian(body[4..]);
                var item = body.Slice(8, 4);
                if (slot is < 0 or >= 19)
                {
                    return false;
                }
                var current = BinaryPrimitives.ReadInt32LittleEndian(_fields["c.+1A4"].AsSpan(4 * slot));
                var id = BinaryPrimitives.ReadInt32LittleEndian(item);
                if (type == 0x11E)
                {
                    Put("c.+1A4", 4 * slot, item);
                }
                else if (id == 0 || id == current)
                {
                    Put("c.+1A4", 4 * slot, [0, 0, 0, 0]);
                }
                return true;
            }
            case 0x17F:
                var flags = BinaryPrimitives.ReadUInt32LittleEndian(body[4..]);
                SetU32("c.+1F0", 0x10, U32("c.+1F0", 0x10) & ~InCombat | flags & InCombat);
                var enemies = body[8..Math.Min(body.Length, 8 + EnemyBlockSize)];
                _enemies = new byte[EnemyBlockSize + 4];
                enemies.CopyTo(_enemies);
                BinaryPrimitives.WriteInt32LittleEndian(_enemies.AsSpan(EnemyBlockSize), enemies.Length / 8);
                return true;
            default:
                return false;
        }
    }

    /// <summary>The hero chunk as the save serializer writes it.</summary>
    public byte[] ToArray()
    {
        var saved = Clone();
        saved.SetU32("o.ref", 0, SavedSlot);
        saved._fields["o.+39"] = [SavedSlot];
        return saved.Write();
    }

    private byte[] Write()
    {
        _fields["pre.sector"] = [.. _fields["o.sector"], 0, 0];
        _fields["pre.x"] = [.. _fields["o.x"]];
        _fields["pre.y"] = [.. _fields["o.y"]];
        _fields["pre.layer"] = [.. _fields["o.layer"], 0, 0, 0];
        var result = new List<byte>();
        foreach (var name in _order)
        {
            result.AddRange(_fields[name]);
        }
        if ((U32("c.+1F0", 0x10) & EnemiesSpotted) != 0)
        {
            result.AddRange(_enemies ?? new byte[EnemyBlockSize + 4]);
        }
        return [.. result];
    }

    /// <summary>The hero's level (hero +0x56).</summary>
    public int Level => BinaryPrimitives.ReadUInt16LittleEndian(_fields["h.+8"].AsSpan(0x56 - 8));

    /// <summary>Experience (hero +0xC).</summary>
    public uint Experience => BinaryPrimitives.ReadUInt32LittleEndian(_fields["h.+8"].AsSpan(0xC - 8));

    /// <summary>Gold (hero +0x46).</summary>
    public uint Gold => BinaryPrimitives.ReadUInt32LittleEndian(_fields["h.+8"].AsSpan(0x46 - 8));

    /// <summary>The object type, the hero's class.</summary>
    public uint Type => U32("o.type", 0);

    /// <summary>The 19 equipment slots (creature +0x1A4): item refs, 0 for empty.</summary>
    public int[] EquipmentSlots => Refs(_fields["c.+1A4"]);

    /// <summary>The ref of the hero's mount (creature +0x570), 0 for none.</summary>
    public int Mount => (int)U32("c.+570", 0);

    /// <summary>The equipment slots of a creature's network data (from 0xFEEDF00D): the 19 refs after 0xC0DEF00D.</summary>
    public static int[]? EquipmentOf(ReadOnlySpan<byte> data)
    {
        var at = data.IndexOf((ReadOnlySpan<byte>)[0x0D, 0xF0, 0xDE, 0xC0]);
        return at >= 0 && data.Length >= at + 4 + 0x4C ? Refs(data.Slice(at + 4, 0x4C)) : null;
    }

    private static int[] Refs(ReadOnlySpan<byte> data)
    {
        var refs = new int[data.Length / 4];
        for (var i = 0; i < refs.Length; i++)
        {
            refs[i] = BinaryPrimitives.ReadInt32LittleEndian(data[(i * 4)..]);
        }
        return refs;
    }

    /// <summary>A full update's object data (from 0xFEEDF00D); the layout must match to the last byte.</summary>
    private bool FullUpdate(ReadOnlySpan<byte> data)
    {
        var r = new Cursor(data);
        if (r.U32() != ObjectMagic)
        {
            return false;
        }
        foreach (var (name, size) in ObjectFields)
        {
            Put("o." + name, 0, r.Take(size));
        }
        foreach (var (name, size) in new[] { ("+28", 4), ("+34", 4), ("+38", 1), ("+39", 1), ("+3C", 4) })
        {
            Put("o." + name, 0, r.Take(size));
        }
        r.Take(4);
        foreach (var (name, size) in new[] { ("+64", 4), ("+F0", 4), ("+60", 4), ("+68", 4), ("+6C", 4), ("+70", 12), ("+D8", 12), ("+E4", 12), ("+94", 2), ("+96", 2), ("+B0", 4) })
        {
            Put("o3." + name, 0, r.Take(size));
        }
        // Object +0x98 goes over the network only.
        r.Take(12);
        r.Take(4);
        Put("c.+1A4", 0, r.Take(0x4C));
        Scalars(ref r);
        Put("c.+2ED", 0, r.Take(0xAD));
        HeroPart(ref r);
        var count = r.U16();
        _fields["c.n39C"] = BitConverter.GetBytes((uint)count);
        _fields["c.v39C"] = r.Take(9 * count).ToArray();
        // A flag the sender computes, not saved.
        r.Take(1);
        Put("c.+570", 0, r.Take(4));
        Put("c.+574", 0, r.Take(2));
        Put("c.+578", 0, r.Take(4));
        return r.AtEnd;
    }

    /// <summary>
    /// cCreatureHero's network part, from its 0xDEADBEEF marker: hero +0x128, experience (+0xC), skill ids (+0x24)
    /// and levels (+0x2C), gold (+0x46), level (+0x56), the combat arts (+0x102) and skills (+0x10E) vectors,
    /// unspent skill points (+0x42) and picks (+0x44), the assigned attribute points (+0x1C..+0x21, raised-by-items
    /// bits, unspent points) and +0x58.
    /// </summary>
    private void HeroPart(ref Cursor r)
    {
        r.Take(4);
        Put("h.+128", 0, r.Take(0x18));
        foreach (var (offset, size) in new[] { (0xC, 4), (0x24, 8), (0x2C, 8), (0x46, 4), (0x56, 2) })
        {
            Put("h.+8", offset - 8, r.Take(size));
        }
        var n = r.U16();
        _fields["h.n102"] = BitConverter.GetBytes(n);
        _fields["h.v102"] = r.Take(22 * n).ToArray();
        n = r.U16();
        _fields["h.n10E"] = BitConverter.GetBytes(n);
        _fields["h.v10E"] = r.Take(38 * n).ToArray();
        foreach (var (offset, size) in new[] { (0x42, 2), (0x44, 2), (0x1C, 8), (0x58, 1) })
        {
            Put("h.+8", offset - 8, r.Take(size));
        }
        // Hero +0x148 goes over the network only.
        r.Take(4);
    }

    private void Scalars(ref Cursor r)
    {
        foreach (var (offset, size) in CreatureScalars)
        {
            Put("c.+1F0", offset - 0x1F0, r.Take(size));
        }
    }

    /// <summary>{i32 x, i32 y, u32 layer, u32 sector} as the movement messages carry it.</summary>
    private void Position(ReadOnlySpan<byte> p)
    {
        Put("o.x", 0, p[..4]);
        Put("o.y", 0, p[4..8]);
        Put("o.layer", 0, p.Slice(8, 1));
        Put("o.sector", 0, p.Slice(12, 2));
    }

    private HeroRecord Clone()
    {
        var copy = new HeroRecord { _order = _order, _enemies = _enemies, _walking = _walking };
        foreach (var (name, value) in _fields)
        {
            copy._fields[name] = (byte[])value.Clone();
        }
        return copy;
    }

    private void Put(string name, int offset, ReadOnlySpan<byte> value) => value.CopyTo(_fields[name].AsSpan(offset));

    private uint U32(string name, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(_fields[name].AsSpan(offset));

    private void SetU32(string name, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(_fields[name].AsSpan(offset), value);

    /// <summary>Reads the save layout into the record's fields, in order.</summary>
    private ref struct Reader(ReadOnlySpan<byte> data, HeroRecord hero)
    {
        private readonly ReadOnlySpan<byte> _data = data;

        public int Offset { get; private set; }

        public void Take(string name, int size)
        {
            hero._fields[name] = _data.Slice(Offset, size).ToArray();
            hero._order.Add(name);
            Offset += size;
        }

        public int Count16(string name)
        {
            Take(name, 2);
            return BinaryPrimitives.ReadUInt16LittleEndian(hero._fields[name]);
        }

        public int Count32(string name)
        {
            Take(name, 4);
            return BinaryPrimitives.ReadInt32LittleEndian(hero._fields[name]);
        }

        public void Skip(int size) => Offset += size;
    }

    private ref struct Cursor(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _offset;

        public readonly bool AtEnd => _offset == _data.Length;

        public ReadOnlySpan<byte> Take(int size)
        {
            var value = _data.Slice(_offset, size);
            _offset += size;
            return value;
        }

        public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));

        public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
    }
}
