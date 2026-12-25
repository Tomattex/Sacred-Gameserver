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
    private const uint Object3DMagic = 0xF00DFACE;
    private const uint ItemMagic = 0xBAADC0DE;
    private const uint CreatureMagic = 0xC0DEF00D;
    private const uint HeroMagic = 0xDEADBEEF;
    private const int DataHeaderSize = 27;

    // Offsets in the data: the header's flags, trigger table entry and owner; the cObject3D part, its facing and its +0xB0; the
    // class's own part, a creature's equipment, its changing fields (+0x1F0..; what 0x11A carries) with its flags
    // (+0x200), quest (+0x245) and master (+0x251), its movement (+0x2ED) and a hero's sheet.
    private const int DataFlags = 12;
    private const int DataPosition = 18;
    private const int DataTrigger = 31;
    private const int DataOwner = 36;
    private const int Data3D = 41;
    private const int Data3DFacing = 65;
    private const int Data3DState = 105;
    private const int DataClass = 121;
    private const int DataEquipment = 125;
    private const int DataCreatureFields = 201;
    private const int DataCreatureFlags = 217;
    private const int DataQuest = 221;
    private const int DataMaster = 233;
    private const int DataMovement = 272;
    private const int DataSheet = 445;

    // In the sheet: the most health (object +0x4D4) and the health (+0x4D8), and a hero's experience.
    private const int DataMaxHealth = DataSheet + 8;
    private const int DataHealth = DataSheet + 12;
    private const int DataExperience = DataSheet + 28;
    private const int CreatureFieldsSize = 71;
    private const int MovementSize = 0xAD;
    private const int ItemRecordSize = 130;

    // Object flags (object +0x14): 0x2 ethereal (not in the world, e.g. carried), 0x10 destroyed, 0x10000000
    // belongs to its sector (spawned there).
    public const uint Ethereal = 0x2;

    /// <summary>The flag of an item that flies (0x13C) until it lands (0x146).</summary>
    private const uint InMotion = 0x100000;
    public const uint Destroyed = 0x10;
    public const uint Open = 0x4000;
    public const uint SectorBound = 0x10000000;

    // 0x400000: set on reading an object in the world. The others the server never takes from a client's data
    // (0x4001230, 0x417D4E) or never sends (0x10000, 0x417AD9).
    private const uint Placed = 0x400000;
    private const uint PrivateFlags = 0x4011230;

    // 0x400: in an equipment slot (its creature at +0x2C); 0x1000: put there by 0x11E.
    private const uint InSlot = 0x400;
    private const uint Worn = 0x1000;

    /// <summary>Set on an object in the world that lands (0x146).</summary>
    private const uint Landed = 0x200;

    // Creature +0x200: a hero that just entered the world; the only flag a movement changes.
    private const uint Protected = 0x80000;
    private const uint MovementFlag = 0x800;

    // In the movement: the points of the path, two dwords each, and how many there are (+0x371).
    private const int PathCount = 0x84;

    private readonly Dictionary<int, Entry> _objects = [];

    public int Count => _objects.Count;

    public static bool IsCreate(ushort type) => type is Create or CreatePos or CreateOther;
    public static bool IsUpdate(ushort type) => type is Update or UpdatePos or UpdateOther;
    public static bool IsDestroy(ushort type) => type is Destroy or DestroyExit;
    public static bool HasPosition(ushort type) => type is CreatePos or UpdatePos or UpdateOther;

    /// <summary>Records an object message. Returns the type to relay: an update for an unknown object becomes a
    /// create, as the original does ("Changed the OBJECT_UPDATE/POS to CREATE/_POS").</summary>
    public ushort Record(int sender, ushort type, ReadOnlySpan<byte> body)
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
            // A create makes the creator the only player that knows the object (0x4CE750).
            var created = new Entry(type, body.ToArray()) { Known = Bit(sender) };
            _objects[reference] = created;
            Read(created, type, sender);
        }
        else if (_objects.TryGetValue(reference, out var entry))
        {
            entry.UpdateType = type;
            entry.UpdateBody = body.ToArray();
            entry.TypeOverride = null;
            Read(entry, type, sender);
        }
        return type;
    }

    /// <summary>
    /// What the original keeps of an object's data (0x417A90 and the readers of the classes): the owner a create
    /// names, the sender if it names none; the trigger table entry; the inventory that holds an item; a creature's
    /// equipment and master. A client can't mark an object as destroyed, and a _POS create puts it in the world.
    /// </summary>
    private static void Read(Entry e, ushort type, int sender)
    {
        var d = DataHeader(e);
        if (IsCreate(type))
        {
            e.Owner = !d.IsEmpty && d[DataOwner] is >= 1 and <= 16 and var owner ? owner : sender;
        }
        if (d.IsEmpty || type == CreateOther)
        {
            return;
        }
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(d[DataFlags..]) & ~(type == CreatePos ? Destroyed | Ethereal : Destroyed);
        if (Has3DPart(d) && (flags & Ethereal) == 0)
        {
            flags |= Placed;
        }
        BinaryPrimitives.WriteUInt32LittleEndian(d[DataFlags..], flags);
        e.JustRead = true;
        e.TriggerIndex = BinaryPrimitives.ReadInt32LittleEndian(d[DataTrigger..]);
        if (HolderAt(d) is { } at)
        {
            var holder = BinaryPrimitives.ReadUInt32LittleEndian(d[at..]);
            e.Holder = holder <= 0x11 ? (int)holder : 0;
        }
        if (IsCreatureData(d))
        {
            e.Equipment = new int[EquipmentSlots];
            for (var i = 0; i < EquipmentSlots; i++)
            {
                e.Equipment[i] = BinaryPrimitives.ReadInt32LittleEndian(d[(DataEquipment + 4 * i)..]);
            }
            e.Master = BinaryPrimitives.ReadInt32LittleEndian(d[DataMaster..]);
        }
    }

    /// <summary>The cObject3D part all objects but effects and arrows have (0x418E30).</summary>
    private static bool Has3DPart(ReadOnlySpan<byte> d) =>
        d.Length >= DataClass && BinaryPrimitives.ReadUInt32LittleEndian(d[Data3D..]) == Object3DMagic;

    /// <summary>
    /// A creature's own part (from 0xC0DEF00D at +121, up to its movement block), read from a full create or update
    /// (0x436828).
    /// </summary>
    private static bool IsCreatureData(ReadOnlySpan<byte> d) =>
        d.Length >= DataMovement + MovementSize && ObjectTypes.IsCreature(BinaryPrimitives.ReadUInt32LittleEndian(d[8..])) &&
        BinaryPrimitives.ReadUInt32LittleEndian(d[DataClass..]) == CreatureMagic;

    /// <summary>
    /// Where an item's data has the inventory that holds it (item +0x1E0): after its n + 1 records of 130 bytes
    /// (0x41E170). Null for other objects.
    /// </summary>
    private static int? HolderAt(ReadOnlySpan<byte> d)
    {
        if (d.Length < DataClass + 6 || BinaryPrimitives.ReadUInt32LittleEndian(d[DataClass..]) != ItemMagic)
        {
            return null;
        }
        var at = DataClass + 6 + ItemRecordSize * (BinaryPrimitives.ReadUInt16LittleEndian(d[(DataClass + 4)..]) + 1);
        return d.Length >= at + 8 && BinaryPrimitives.ReadUInt32LittleEndian(d[(at + 4)..]) == ItemMagic ? at : null;
    }

    /// <summary>
    /// 0x11A {u32 ref, u32 type, 0xC0DEF00D, 71 bytes}: a creature's changing fields (+0x1F0..+0x2CC), in the layout
    /// they have in its full data; 0x11B, the same with a hero's sheet (0x4CEA6A). 0x11C {u32 ref, u32 quest, u32 flags}:
    /// the quest it belongs to (+0x245) and the object's flags (0x4C571C).
    /// </summary>
    public void Change(ushort type, ReadOnlySpan<byte> body)
    {
        if (body.Length < 12 || !_objects.TryGetValue(BinaryPrimitives.ReadInt32LittleEndian(body), out var e) ||
            DataHeader(e) is not { IsEmpty: false } d || !IsCreatureData(d))
        {
            return;
        }
        switch (type)
        {
            case 0x11A when body.Length >= 12 + CreatureFieldsSize:
                body.Slice(12, CreatureFieldsSize).CopyTo(d[DataCreatureFields..]);
                e.Master = BinaryPrimitives.ReadInt32LittleEndian(d[DataMaster..]);
                break;
            case 0x11B when HeroSheetSize(d[DataSheet..]) is { } old && HeroSheetSize(body[12..]) is { } size && size == body.Length - 12:
                var data = new byte[d.Length - old + size];
                d[..DataSheet].CopyTo(data);
                body[12..].CopyTo(data.AsSpan(DataSheet));
                d[(DataSheet + old)..].CopyTo(data.AsSpan(DataSheet + size));
                e.ReplaceData(data);
                break;
            case 0x11C:
                body.Slice(4, 4).CopyTo(d[DataQuest..]);
                body.Slice(8, 4).CopyTo(d[DataFlags..]);
                break;
        }
    }

    /// <summary>The length of a hero's sheet (from 0xDEADBEEF) in its data or a 0x11B: it has two lists.</summary>
    private static int? HeroSheetSize(ReadOnlySpan<byte> sheet)
    {
        const int Arts = 4 + 0x18 + 26;
        if (sheet.Length < Arts + 2 || BinaryPrimitives.ReadUInt32LittleEndian(sheet) != HeroMagic)
        {
            return null;
        }
        var skills = Arts + 2 + 22 * BinaryPrimitives.ReadUInt16LittleEndian(sheet[Arts..]);
        if (sheet.Length < skills + 2)
        {
            return null;
        }
        var size = skills + 2 + 38 * BinaryPrimitives.ReadUInt16LittleEndian(sheet[skills..]) + 17;
        return sheet.Length >= size ? size : null;
    }

    /// <summary>
    /// 0x161 (a path), 0x163 (the whole movement block): how a creature moves (+0x1F8, +0x200 bit 0x800, +0x2ED), after
    /// {u32 ref, u32, i32 x, i32 y, u32 layer, u32 sector, u32} (0x436E1E, 0x436F86). An attack, 0x17C, ends its path.
    /// </summary>
    public void SetMovement(ushort type, ReadOnlySpan<byte> body)
    {
        if (!_objects.TryGetValue(BinaryPrimitives.ReadInt32LittleEndian(body), out var e) ||
            DataHeader(e) is not { IsEmpty: false } d || !IsCreatureData(d))
        {
            return;
        }
        var movement = d.Slice(DataMovement, MovementSize);
        if (type == 0x17C)
        {
            movement.Slice(PathCount, 4).Clear();
            return;
        }
        if (body.Length < 36)
        {
            return;
        }
        if (type == 0x163 && body.Length >= 36 + MovementSize)
        {
            body.Slice(36, MovementSize).CopyTo(movement);
        }
        else if (type == 0x161 && body.Length >= 44 && BinaryPrimitives.ReadInt32LittleEndian(body[40..]) is >= 0 and <= 16 and var points &&
            body.Length >= 44 + 8 * points)
        {
            body.Slice(36, 8).CopyTo(movement[0x80..]);
            body.Slice(44, 8 * points).CopyTo(movement);
            if (points > 0)
            {
                // The path starts where the copy still is.
                d.Slice(DataPosition, 8).CopyTo(movement);
            }
        }
        else
        {
            return;
        }
        body.Slice(28, 4).CopyTo(d[(DataCreatureFields + 8)..]);
        var flags = d[DataCreatureFlags..];
        BinaryPrimitives.WriteUInt32LittleEndian(flags, BinaryPrimitives.ReadUInt32LittleEndian(flags) & ~MovementFlag |
            BinaryPrimitives.ReadUInt32LittleEndian(body[32..]) & MovementFlag);
    }

    /// <summary>Clears a creature's flag 0x80000 (+0x200), the protection of a hero that just entered the world.</summary>
    public void EndProtection(int reference)
    {
        if (_objects.TryGetValue(reference, out var e) && DataHeader(e) is { IsEmpty: false } d && IsCreatureData(d))
        {
            var flags = d[DataCreatureFlags..];
            BinaryPrimitives.WriteUInt32LittleEndian(flags, BinaryPrimitives.ReadUInt32LittleEndian(flags) & ~Protected);
        }
    }

    /// <summary>A creature was killed: +0xB0 bit 2, no health left.</summary>
    public void MarkDead(int reference)
    {
        if (SheetOwner(reference) is { IsEmpty: false } d)
        {
            d[Data3DState] |= 2;
            BinaryPrimitives.WriteInt32LittleEndian(d[DataHealth..], 0);
        }
    }

    /// <summary>0x128 {u32 creature, u32 health}: ignored unless it is below the most the creature has (0x4C5AE3).</summary>
    public void SetHealth(int reference, uint health)
    {
        if (SheetOwner(reference) is { IsEmpty: false } d && health < BinaryPrimitives.ReadUInt32LittleEndian(d[DataMaxHealth..]))
        {
            BinaryPrimitives.WriteUInt32LittleEndian(d[DataHealth..], health);
        }
    }

    /// <summary>0x127 {u32 creature, u32 experience}: what it gains.</summary>
    public void AddExperience(int reference, uint amount)
    {
        if (SheetOwner(reference) is { IsEmpty: false } d)
        {
            var total = d[DataExperience..];
            BinaryPrimitives.WriteUInt32LittleEndian(total, BinaryPrimitives.ReadUInt32LittleEndian(total) + amount);
        }
    }

    /// <summary>The data of a creature with a sheet, else nothing.</summary>
    private Span<byte> SheetOwner(int reference) =>
        _objects.TryGetValue(reference, out var e) && DataHeader(e) is { IsEmpty: false } d && IsCreatureData(d) &&
        d.Length >= DataExperience + 4 && BinaryPrimitives.ReadUInt32LittleEndian(d[DataSheet..]) == HeroMagic
            ? d
            : default;

    /// <summary>
    /// The object's data as the original writes it for a player: the client's, but for the flags the server keeps
    /// to itself, the one it sets on reading (+0xB0 4), what it knows better (owner, equipment, master, trigger) and
    /// an item's inventory, which it never tells.
    /// </summary>
    private static byte[] Serialize(Entry e)
    {
        var data = e.Data.ToArray();
        var d = data.AsSpan();
        if (e.Header is null || DataHeader(e).IsEmpty)
        {
            return data;
        }
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(d[DataFlags..]) & ~PrivateFlags | (e.Equipped ? Worn : 0) | (e.Landed ? Landed : 0);
        if (Has3DPart(d))
        {
            d[Data3DState] = (byte)(e.JustRead ? d[Data3DState] | 4 : d[Data3DState] & ~4);
        }
        BinaryPrimitives.WriteUInt32LittleEndian(d[8..], e.TypeOverride ?? BinaryPrimitives.ReadUInt32LittleEndian(d[8..]));
        BinaryPrimitives.WriteUInt32LittleEndian(d[DataFlags..], flags);
        BinaryPrimitives.WriteInt32LittleEndian(d[DataTrigger..], e.TriggerIndex);
        d[DataOwner] = (byte)e.Owner;
        if (HolderAt(d) is { } holder)
        {
            BinaryPrimitives.WriteInt32LittleEndian(d[holder..], 0);
        }
        if (IsCreatureData(d))
        {
            for (var i = 0; i < EquipmentSlots; i++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(d[(DataEquipment + 4 * i)..], e.Equipment?[i] ?? 0);
            }
            BinaryPrimitives.WriteInt32LittleEndian(d[DataMaster..], e.Master);
            // Creature +0x1F4, +0x200 and +0x2B7: bits the reader keeps from the server's own copy.
            BinaryPrimitives.WriteUInt32LittleEndian(d[(DataCreatureFields + 4)..],
                BinaryPrimitives.ReadUInt32LittleEndian(d[(DataCreatureFields + 4)..]) & ~0x44000000u);
            BinaryPrimitives.WriteUInt32LittleEndian(d[DataCreatureFlags..],
                BinaryPrimitives.ReadUInt32LittleEndian(d[DataCreatureFlags..]) & ~0xE2009Cu);
            BinaryPrimitives.WriteUInt16LittleEndian(d[(DataCreatureFields + 49)..],
                (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(d[(DataCreatureFields + 49)..]) & 0xD408));
        }
        return data;
    }

    /// <summary>
    /// The hero riding the creature (+0x570, before the last six bytes of its data), 0 for none; and whether its
    /// owner may lose it to a player nearer to it (+0x200 bit 0 clear).
    /// </summary>
    public (int Rider, bool Bound) RiderOf(int creature)
    {
        if (!_objects.TryGetValue(creature, out var e) || DataHeader(e) is not { IsEmpty: false } d || !IsCreatureData(d) || d.Length < DataSheet + 10)
        {
            return (0, false);
        }
        return (BinaryPrimitives.ReadInt32LittleEndian(d[^10..]), (d[DataCreatureFlags] & 1) != 0);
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

    /// <summary>
    /// The creature puts the item into an equipment slot (0x43AEB0), in the place of what was there. The item is
    /// carried from then on and faces along x.
    /// </summary>
    public void Equip(int creature, int slot, int item)
    {
        if (slot is < 0 or >= EquipmentSlots || !_objects.TryGetValue(creature, out var e))
        {
            return;
        }
        Unequip(creature, slot, 0);
        e.Equipment ??= new int[EquipmentSlots];
        e.Equipment[slot] = item;
        if (!_objects.TryGetValue(item, out var worn) || DataHeader(worn) is not { IsEmpty: false } d)
        {
            return;
        }
        ChangeFlags(item, Ethereal | InSlot, 1 | 0x100000);
        Move(item, 0, 0, 0, 0);
        worn.Equipped = true;
        worn.JustRead = false;
        if (Has3DPart(d))
        {
            BinaryPrimitives.WriteSingleLittleEndian(d[Data3DFacing..], 1);
            d.Slice(Data3DFacing + 4, 8).Clear();
        }
    }

    /// <summary>The creature empties an equipment slot, if <paramref name="item"/> is 0 or what the slot holds (0x43B4D0).</summary>
    public void Unequip(int creature, int slot, int item)
    {
        if (slot is >= 0 and < EquipmentSlots && _objects.TryGetValue(creature, out var e) && e.Equipment is { } slots &&
            (item == 0 || slots[slot] == item))
        {
            if (_objects.TryGetValue(slots[slot], out var worn))
            {
                ChangeFlags(slots[slot], 0, InSlot);
                worn.Equipped = false;
            }
            slots[slot] = 0;
        }
    }

    /// <summary>An item's records, its upgrades' first and its own last (<see cref="ItemData.RecordSize"/> each); empty for anything else.</summary>
    public Span<byte> ItemRecords(int reference)
    {
        const int records = DataClass + 6;
        if (!_objects.TryGetValue(reference, out var e) || DataHeader(e) is not { IsEmpty: false } d || d.Length < records ||
            BinaryPrimitives.ReadUInt32LittleEndian(d[DataClass..]) != ItemMagic)
        {
            return [];
        }
        var size = (BinaryPrimitives.ReadUInt16LittleEndian(d[(DataClass + 4)..]) + 1) * ItemData.RecordSize;
        return d.Length >= records + size ? d.Slice(records, size) : [];
    }

    /// <summary>
    /// 0x146: an item has landed (0x4969D0, 0x46D760), turned by <paramref name="degrees"/>: the direction on the
    /// screen, taken through the game's projection (0x418415, 0x478270). A carried one gets the position too.
    /// </summary>
    public void Land(int item, int x, int y, uint layer, int sector, float degrees)
    {
        if (!_objects.TryGetValue(item, out var e))
        {
            return;
        }
        var carried = (Flags(item) & Ethereal) != 0;
        ChangeFlags(item, 0, carried ? InMotion : InMotion | 1);
        e.Landed |= !carried;
        Move(item, x, y, layer, sector);
        var d = DataHeader(e);
        if (Has3DPart(d) && ObjectTypes.CanFly(TypeOf(item) ?? 0))
        {
            const double along = 0.8944271802902222, across = 0.4472135901451111, scale = 1.25;
            var angle = degrees * (double)0.0174532923847f;
            double cos = (float)Math.Cos(angle), sin = (float)Math.Sin(angle);
            BinaryPrimitives.WriteSingleLittleEndian(d[Data3DFacing..], (float)((across * cos + along * sin) * scale));
            BinaryPrimitives.WriteSingleLittleEndian(d[(Data3DFacing + 4)..], (float)((along * sin - across * cos) * scale));
            BinaryPrimitives.WriteSingleLittleEndian(d[(Data3DFacing + 8)..], 0);
        }
    }

    /// <summary>An item flies off whatever wore it (0x4184C2, 0x4189B0): no longer worn, in motion.</summary>
    public void TakeOff(int item)
    {
        if (_objects.TryGetValue(item, out var e))
        {
            ChangeFlags(item, InMotion, InSlot | 0x800000 | ((Flags(item) & Ethereal) == 0 ? 1u : 0));
            e.Landed = false;
            e.JustRead = false;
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
        var data = Serialize(e);
        var body = new byte[PositionHeaderSize + data.Length];
        BinaryPrimitives.WriteInt32LittleEndian(body, reference);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4), e.TypeOverride ?? h.Type);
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
        return (Create, PlainBody(reference)!);
    }

    /// <summary>The object as a message body without a position, {ref, type, data}; null without a header.</summary>
    public byte[]? PlainBody(int reference)
    {
        if (!_objects.TryGetValue(reference, out var e) || e.Header is not { } h)
        {
            return null;
        }
        var data = Serialize(e);
        var body = new byte[8 + data.Length];
        BinaryPrimitives.WriteInt32LittleEndian(body, reference);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4), e.TypeOverride ?? h.Type);
        data.CopyTo(body.AsSpan(8));
        return body;
    }

    private static ushort Bit(int slot) => slot is >= 1 and <= 16 ? (ushort)(1 << (slot - 1)) : (ushort)0;

    private readonly record struct ObjectHeader(uint Type, uint Flags, uint Sector, int X, int Y, uint Layer);

    private sealed class Entry(ushort createType, byte[] createBody)
    {
        /// <summary>Object +0x39: the player that simulates the object.</summary>
        public int Owner { get; set; }
        public ushort CreateType { get; } = createType;
        public byte[] CreateBody { get; } = createBody;
        public ushort UpdateType { get; set; }
        public byte[]? UpdateBody { get; set; }

        /// <summary>Bit n-1: player n has the object.</summary>
        public ushort Known { get; set; }

        public uint? TypeOverride { get; set; }

        /// <summary>An 0x11E put the item into an equipment slot.</summary>
        public bool Equipped { get; set; }

        public bool Landed { get; set; }

        /// <summary>The server read the object's data and didn't touch its state since (+0xB0 bit 4).</summary>
        public bool JustRead { get; set; }

        public int Holder { get; set; }

        public int[]? Equipment { get; set; }

        public int Master { get; set; }

        public int TriggerIndex { get; set; }

        public List<(int Creature, bool Active)>? Mercenaries { get; set; }

        public ushort LatestType => UpdateBody is null ? CreateType : UpdateType;
        private byte[] LatestBody => UpdateBody ?? CreateBody;

        public byte[] LatestMessage => LatestBody;

        public Span<byte> Data => LatestBody.AsSpan(HasPosition(LatestType) ? PositionHeaderSize : 8);

        public void ReplaceData(ReadOnlySpan<byte> data)
        {
            var header = HasPosition(LatestType) ? PositionHeaderSize : 8;
            var body = new byte[header + data.Length];
            LatestBody.AsSpan(0, header).CopyTo(body);
            data.CopyTo(body.AsSpan(header));
            UpdateType = LatestType;
            UpdateBody = body;
        }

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
