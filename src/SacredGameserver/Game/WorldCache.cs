using System.Buffers.Binary;

namespace SacredGameserver.Game;

/// <summary>
/// The objects the players created, as the last create and update message of each. The original keeps real objects
/// and serializes them for players entering a sector (UpdateSector 0x4CD040, 0x4CD4E0); replaying the messages gives
/// a player the same objects, with their state as of the last full update.
/// </summary>
public sealed class WorldCache
{
    // Object messages (0x4CE750): +0 u32 ref, +4 u32 object type, then for the _POS variants four dwords of
    // position (x, y, layer, sector) and the object's own data.
    public const ushort Create = 0x16E;
    public const ushort CreatePos = 0x16F;
    public const ushort CreateOther = 0x16D;
    public const ushort Update = 0x16C;
    public const ushort UpdatePos = 0x169;
    public const ushort UpdateOther = 0x16B;
    public const ushort Destroy = 0x166;
    public const ushort DestroyExit = 0x167;

    private const int PositionHeaderSize = 24;

    public const int EquipmentSlots = 19;
    public const int MountSlot = 18;

    // The object's data starts with its own header: u32 0xFEEDF00D, u32 ref, u32 type, u32 flags, u16 sector,
    // i32 x, i32 y, u8 layer. It carries the position also when the message doesn't.
    private const uint DataMagic = 0xFEEDF00D;
    private const uint CreatureMagic = 0xC0DEF00D;
    private const int DataHeaderSize = 27;

    // Object flags (object +0x14): 0x2 ethereal (not in the world, e.g. carried), 0x10 destroyed, 0x10000000
    // belongs to its sector (spawned there).
    public const uint Ethereal = 0x2;
    public const uint Destroyed = 0x10;
    public const uint Open = 0x4000;
    public const uint SectorBound = 0x10000000;

    private readonly Dictionary<int, Entry> _objects = [];

    public int Count => _objects.Count;

    public static bool IsCreate(ushort type) => type is Create or CreatePos or CreateOther;
    public static bool IsUpdate(ushort type) => type is Update or UpdatePos or UpdateOther;
    public static bool IsDestroy(ushort type) => type is Destroy or DestroyExit;
    public static bool HasPosition(ushort type) => type is CreatePos or UpdatePos or UpdateOther;

    /// <summary>Records an object message. Returns the type to relay: an update for an unknown object becomes a
    /// create, as the original does ("Changed the OBJECT_UPDATE/POS to CREATE/_POS").</summary>
    public ushort Record(int owner, ushort type, ReadOnlySpan<byte> body)
    {
        if (body.Length < 8)
        {
            return type;
        }
        var reference = BinaryPrimitives.ReadInt32LittleEndian(body);
        if (IsDestroy(type))
        {
            _objects.Remove(reference);
            return type;
        }
        if (IsUpdate(type) && !_objects.ContainsKey(reference))
        {
            type = type == Update ? Create : CreatePos;
        }
        if (IsCreate(type))
        {
            // A create makes the creator the only player that knows the object (0x4CE750). What the server learned
            // from other messages, where the object is kept and what it wears (unless the data says), stays.
            var previous = _objects.GetValueOrDefault(reference);
            _objects[reference] = new Entry(owner, type, body.ToArray())
            {
                Known = Bit(owner),
                Holder = previous?.Holder ?? 0,
                Equipment = EquipmentIn(type, body) ?? previous?.Equipment,
                Master = previous?.Master ?? 0,
                TriggerIndex = previous?.TriggerIndex ?? 0,
                Mercenaries = previous?.Mercenaries,
            };
        }
        else if (_objects.TryGetValue(reference, out var entry))
        {
            entry.Owner = owner;
            entry.UpdateType = type;
            entry.UpdateBody = body.ToArray();
            entry.TypeOverride = null;
            entry.Equipment = EquipmentIn(type, body) ?? entry.Equipment;
        }
        return type;
    }

    /// <summary>
    /// A creature's equipment slots in a full create or update (all but 0x16D; 0x436828): data +125, after the
    /// creature's own header 0xC0DEF00D at +121; null for other objects and messages.
    /// </summary>
    private static int[]? EquipmentIn(ushort type, ReadOnlySpan<byte> body)
    {
        var at = HasPosition(type) ? PositionHeaderSize : 8;
        if (type == CreateOther || body.Length < at + 125 + 4 * EquipmentSlots || DataType(type, body) is not { } dataType ||
            !ObjectTypes.IsCreature(dataType) || BinaryPrimitives.ReadUInt32LittleEndian(body[(at + 121)..]) != CreatureMagic)
        {
            return null;
        }
        var slots = new int[EquipmentSlots];
        for (var i = 0; i < EquipmentSlots; i++)
        {
            slots[i] = BinaryPrimitives.ReadInt32LittleEndian(body[(at + 125 + 4 * i)..]);
        }
        return slots;
    }

    public void Remove(int reference) => _objects.Remove(reference);

    /// <summary>
    /// The object moved (0x161..0x163, 0x146, 0x165, 0x179): the position in its latest message, and in the header
    /// of its data, becomes the new one, as the server's copy does (0x46D760).
    /// </summary>
    public void Move(int reference, int x, int y, uint layer, int sector)
    {
        if (!_objects.TryGetValue(reference, out var e))
        {
            return;
        }
        var body = e.LatestMessage.AsSpan();
        if (HasPosition(e.LatestType) && body.Length >= PositionHeaderSize)
        {
            BinaryPrimitives.WriteInt32LittleEndian(body[8..], x);
            BinaryPrimitives.WriteInt32LittleEndian(body[12..], y);
            BinaryPrimitives.WriteUInt32LittleEndian(body[16..], layer);
            BinaryPrimitives.WriteInt32LittleEndian(body[20..], sector);
        }
        var d = DataHeader(e);
        if (!d.IsEmpty)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(d[16..], (ushort)sector);
            BinaryPrimitives.WriteInt32LittleEndian(d[18..], x);
            BinaryPrimitives.WriteInt32LittleEndian(d[22..], y);
            d[26] = (byte)layer;
        }
    }

    /// <summary>The object's flags (object +0x14), null when its data has no header to keep them in.</summary>
    public uint? Flags(int reference)
    {
        if (!_objects.TryGetValue(reference, out var e))
        {
            return null;
        }
        var d = DataHeader(e);
        return d.IsEmpty ? null : BinaryPrimitives.ReadUInt32LittleEndian(d[12..]);
    }

    /// <summary>Sets and clears flags in the header of the object's data, as the server's copy does.</summary>
    public void ChangeFlags(int reference, uint set, uint clear)
    {
        if (!_objects.TryGetValue(reference, out var e))
        {
            return;
        }
        var d = DataHeader(e);
        if (!d.IsEmpty)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(d[12..], (BinaryPrimitives.ReadUInt32LittleEndian(d[12..]) | set) & ~clear);
        }
    }

    /// <summary>The header at the start of the object's data (0xFEEDF00D ...), empty when it has none.</summary>
    private static Span<byte> DataHeader(Entry e)
    {
        if (e.LatestMessage.Length < (HasPosition(e.LatestType) ? PositionHeaderSize : 8))
        {
            return [];
        }
        var d = e.Data;
        return d.Length >= DataHeaderSize && BinaryPrimitives.ReadUInt32LittleEndian(d) == DataMagic ? d : [];
    }

    /// <summary>Whether the player in <paramref name="slot"/> has the object (object +0x3A).</summary>
    public bool Knows(int reference, int slot) =>
        _objects.TryGetValue(reference, out var e) && (e.Known & Bit(slot)) != 0;

    public void MarkKnown(int reference, int slot)
    {
        if (_objects.TryGetValue(reference, out var e))
        {
            e.Known |= Bit(slot);
        }
    }

    /// <summary>A player left: whoever takes the slot next knows nothing.</summary>
    public void Forget(int slot)
    {
        foreach (var e in _objects.Values)
        {
            e.Known &= (ushort)~Bit(slot);
        }
    }

    /// <summary>The player no longer has the object (0x168).</summary>
    public void Unknow(int reference, int slot)
    {
        if (_objects.TryGetValue(reference, out var e))
        {
            e.Known &= (ushort)~Bit(slot);
        }
    }

    public bool Contains(int reference) => _objects.ContainsKey(reference);

    public int OwnerOf(int reference) => _objects.TryGetValue(reference, out var e) ? e.Owner : 0;

    /// <summary>Every object, by ref.</summary>
    public List<int> References() => [.. _objects.Keys.Order()];

    /// <summary>The objects a player owns, by ref.</summary>
    public List<int> OwnedBy(int slot) => [.. _objects.Where(o => o.Value.Owner == slot).Select(o => o.Key).Order()];

    /// <summary>
    /// The inventory that holds the object (item +0x1E0): 1..16 a hero's, 0x11 the second one (the trade or the
    /// stash), 0 none.
    /// </summary>
    public int HolderOf(int reference) => _objects.TryGetValue(reference, out var e) ? e.Holder : 0;

    public void SetHolder(int reference, int holder)
    {
        if (_objects.TryGetValue(reference, out var e))
        {
            e.Holder = holder;
        }
    }

    /// <summary>A creature's 19 equipment slots (creature +0x1A4; slot 18 the mount), 0 where empty.</summary>
    public int[] EquipmentOf(int creature) =>
        _objects.TryGetValue(creature, out var e) && e.Equipment is { } slots ? [.. slots] : new int[EquipmentSlots];

    /// <summary>The creature puts the item into an equipment slot (0x43AEB0).</summary>
    public void Equip(int creature, int slot, int item)
    {
        if (slot is >= 0 and < EquipmentSlots && _objects.TryGetValue(creature, out var e))
        {
            e.Equipment ??= new int[EquipmentSlots];
            e.Equipment[slot] = item;
        }
    }

    /// <summary>The creature empties an equipment slot, if <paramref name="item"/> is 0 or what the slot holds (0x43B4D0).</summary>
    public void Unequip(int creature, int slot, int item)
    {
        if (slot is >= 0 and < EquipmentSlots && _objects.TryGetValue(creature, out var e) && e.Equipment is { } slots &&
            (item == 0 || slots[slot] == item))
        {
            slots[slot] = 0;
        }
    }

    /// <summary>The trigger table entry the object uses (object +0x34, set by 0x174), 0 for none.</summary>
    public int TriggerIndexOf(int reference) => _objects.TryGetValue(reference, out var e) ? e.TriggerIndex : 0;

    public void SetTriggerIndex(int reference, int index)
    {
        if (_objects.TryGetValue(reference, out var e))
        {
            e.TriggerIndex = index;
        }
    }

    /// <summary>The hero a creature is a mercenary of (creature +0x251), 0 for none.</summary>
    public int MasterOf(int creature) => _objects.TryGetValue(creature, out var e) ? e.Master : 0;

    /// <summary>A hero's mercenaries, in the order they were hired (hero +0x39C), and whether each is active.</summary>
    public List<(int Creature, bool Active)> MercenariesOf(int hero) =>
        _objects.TryGetValue(hero, out var e) && e.Mercenaries is { } list ? [.. list] : [];

    /// <summary>A hero hires a creature (0x4376B0); a creature hiring one only changes the creature's side.</summary>
    public void Hire(int master, int creature, bool active)
    {
        if (master is < 1 or > 16 || !_objects.TryGetValue(master, out var hero) || !_objects.TryGetValue(creature, out var hired))
        {
            return;
        }
        hired.Master = master;
        hero.Mercenaries ??= [];
        var index = hero.Mercenaries.FindIndex(m => m.Creature == creature);
        if (index >= 0)
        {
            hero.Mercenaries[index] = (creature, active);
        }
        else
        {
            hero.Mercenaries.Add((creature, active));
        }
    }

    /// <summary>The hero lets a mercenary go (0x437930).</summary>
    public void Dismiss(int master, int creature)
    {
        if (_objects.TryGetValue(master, out var hero))
        {
            hero.Mercenaries?.RemoveAll(m => m.Creature == creature);
        }
        if (_objects.TryGetValue(creature, out var hired) && hired.Master == master)
        {
            hired.Master = 0;
        }
    }

    /// <summary>The hero (1..16) that has the item in an equipment slot, 0 for none.</summary>
    public int EquippedBy(int item)
    {
        for (var hero = 1; hero <= 16; hero++)
        {
            if (_objects.TryGetValue(hero, out var e) && e.Equipment is { } slots && Array.IndexOf(slots, item) >= 0)
            {
                return hero;
            }
        }
        return 0;
    }

    public void SetOwner(int reference, int slot)
    {
        if (_objects.TryGetValue(reference, out var e))
        {
            e.Owner = slot;
        }
    }

    /// <summary>The object's flags (object +0x14) and sector, from its own header; 0 when it has none.</summary>
    public (uint Flags, int Sector) FlagsAndSector(int reference) =>
        _objects.TryGetValue(reference, out var e) && e.Header is { } h ? (h.Flags, (int)h.Sector) : (0, 0);

    /// <summary>The object's position in the world, null for an object without a header.</summary>
    public (int X, int Y)? Position(int reference) =>
        _objects.TryGetValue(reference, out var e) && e.Header is { } h ? (h.X, h.Y) : null;

    /// <summary>The object's type (object +0x10, data +8), null for an object without a header.</summary>
    public uint? TypeOf(int reference) =>
        _objects.TryGetValue(reference, out var e) ? e.TypeOverride ?? e.Header?.Type : null;

    /// <summary>
    /// The type field of the object's latest message and its object data (from 0xFEEDF00D), null for an unknown
    /// object.
    /// </summary>
    public (uint Type, byte[] Data)? LatestData(int reference) =>
        _objects.TryGetValue(reference, out var e) && e.LatestMessage is { Length: >= 8 } body
            ? (BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(4)), e.Data.ToArray())
            : null;

    public void Clear() => _objects.Clear();

    /// <summary>The type the object was created with (creature +0x3B0).</summary>
    public uint? CreatedType(int reference) =>
        _objects.TryGetValue(reference, out var e) ? DataType(e.CreateType, e.CreateBody) : null;

    /// <summary>
    /// The type in a create or update message's object data (data +8), which is what the server's copy takes; the
    /// message's own type field when the data has no header.
    /// </summary>
    public static uint? DataType(ushort messageType, ReadOnlySpan<byte> body)
    {
        var offset = HasPosition(messageType) ? PositionHeaderSize : 8;
        if (body.Length >= offset + 12 && BinaryPrimitives.ReadUInt32LittleEndian(body[offset..]) == DataMagic)
        {
            return BinaryPrimitives.ReadUInt32LittleEndian(body[(offset + 8)..]);
        }
        return body.Length >= 8 ? BinaryPrimitives.ReadUInt32LittleEndian(body[4..]) : null;
    }

    /// <summary>0x1D2 changes a creature's type in the server's copy (0x44D2E0) until its owner sends it again.</summary>
    public void SetType(int reference, uint type)
    {
        if (_objects.TryGetValue(reference, out var e))
        {
            e.TypeOverride = type;
        }
    }

    /// <summary>The objects in the world in <paramref name="sector"/>, ethereal ones left out, by ref.</summary>
    public IEnumerable<int> InSector(int sector) => _objects
        .Where(o => o.Value.Header is { } h && h.Sector == sector && (h.Flags & Ethereal) == 0)
        .Select(o => o.Key)
        .Order();

    /// <summary>
    /// The object as a _POS message body, which is how the original sends an object of a sector (0x4CDA80): ref,
    /// type, x, y, layer, sector, then the object's data from its latest create or update.
    /// </summary>
    public byte[]? PositionBody(int reference)
    {
        if (!_objects.TryGetValue(reference, out var e) || e.Header is not { } h)
        {
            return null;
        }
        var data = e.Data;
        var body = new byte[PositionHeaderSize + data.Length];
        BinaryPrimitives.WriteInt32LittleEndian(body, reference);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4), h.Type);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(8), h.X);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(12), h.Y);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(16), h.Layer);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(20), h.Sector);
        data.CopyTo(body.AsSpan(PositionHeaderSize));
        return body;
    }

    /// <summary>
    /// The object as UpdateSector sends it (0x4CD040): a _POS create, or a plain one {ref, type, data} when it has no
    /// position (x, y and layer 0, e.g. a carried item); null for an object without a header.
    /// </summary>
    public (ushort Type, byte[] Body)? CreateMessage(int reference)
    {
        if (!_objects.TryGetValue(reference, out var e) || e.Header is not { } h)
        {
            return null;
        }
        if (h.X != 0 || h.Y != 0 || h.Layer != 0)
        {
            return (CreatePos, PositionBody(reference)!);
        }
        var data = e.Data;
        var body = new byte[8 + data.Length];
        BinaryPrimitives.WriteInt32LittleEndian(body, reference);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4), h.Type);
        data.CopyTo(body.AsSpan(8));
        return (Create, body);
    }

    /// <summary>The messages that recreate every object: its create, then its latest update.</summary>
    public IEnumerable<(int Reference, int Owner, ushort Type, byte[] Body)> Snapshot()
    {
        foreach (var (reference, e) in _objects)
        {
            yield return (reference, e.Owner, e.CreateType, e.CreateBody);
            if (e.UpdateBody is not null)
            {
                yield return (reference, e.Owner, e.UpdateType, e.UpdateBody);
            }
        }
    }

    private static ushort Bit(int slot) => slot is >= 1 and <= 16 ? (ushort)(1 << (slot - 1)) : (ushort)0;

    private readonly record struct ObjectHeader(uint Type, uint Flags, uint Sector, int X, int Y, uint Layer);

    private sealed class Entry(int owner, ushort createType, byte[] createBody)
    {
        public int Owner { get; set; } = owner;
        public ushort CreateType { get; } = createType;
        public byte[] CreateBody { get; } = createBody;
        public ushort UpdateType { get; set; }
        public byte[]? UpdateBody { get; set; }

        /// <summary>Bit n-1: player n has the object.</summary>
        public ushort Known { get; set; }

        public uint? TypeOverride { get; set; }

        public int Holder { get; set; }

        public int[]? Equipment { get; set; }

        public int Master { get; set; }

        public int TriggerIndex { get; set; }

        public List<(int Creature, bool Active)>? Mercenaries { get; set; }

        public ushort LatestType => UpdateBody is null ? CreateType : UpdateType;
        private byte[] LatestBody => UpdateBody ?? CreateBody;

        public byte[] LatestMessage => LatestBody;

        public Span<byte> Data => LatestBody.AsSpan(HasPosition(LatestType) ? PositionHeaderSize : 8);

        public ObjectHeader? Header
        {
            get
            {
                if (LatestBody.Length < (HasPosition(LatestType) ? PositionHeaderSize : 8))
                {
                    return null;
                }
                var d = Data;
                if (d.Length >= DataHeaderSize && BinaryPrimitives.ReadUInt32LittleEndian(d) == DataMagic)
                {
                    return new ObjectHeader(
                        BinaryPrimitives.ReadUInt32LittleEndian(d[8..]),
                        BinaryPrimitives.ReadUInt32LittleEndian(d[12..]),
                        BinaryPrimitives.ReadUInt16LittleEndian(d[16..]),
                        BinaryPrimitives.ReadInt32LittleEndian(d[18..]),
                        BinaryPrimitives.ReadInt32LittleEndian(d[22..]),
                        d[26]);
                }
                if (!HasPosition(LatestType))
                {
                    return null;
                }
                var b = LatestBody.AsSpan();
                return new ObjectHeader(
                    BinaryPrimitives.ReadUInt32LittleEndian(b[4..]),
                    0,
                    BinaryPrimitives.ReadUInt32LittleEndian(b[20..]),
                    BinaryPrimitives.ReadInt32LittleEndian(b[8..]),
                    BinaryPrimitives.ReadInt32LittleEndian(b[12..]),
                    BinaryPrimitives.ReadUInt32LittleEndian(b[16..]));
            }
        }
    }
}
