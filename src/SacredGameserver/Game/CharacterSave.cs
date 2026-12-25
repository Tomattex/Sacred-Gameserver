using System.Buffers.Binary;

namespace SacredGameserver.Game;

/// <summary>
/// A Closed Net character between loading and saving: the savegame the lobby sent, brought up to date from what the
/// client sends during the game, and written back the way the game's own writer would (ItemDataMgr::saveHero
/// 0x46E7E0, which gameserver.exe has but never calls). What the network never carries stays as it was loaded:
/// the explored map, the hero's animation state and a few runtime fields.
/// </summary>
public sealed class CharacterSave
{
    // The lobby's data: u8 preview[556], i32 zlib length, then u32 plain length and zlib (CompressMemory).
    private const int PreviewSize = 556;
    private const int BlobOffset = PreviewSize + 4;

    // Client messages kept for the save (handlers in gameserver.exe: 0x4C5D3E, 0x4C5DF0, ...).
    private const ushort InventoryUpload = 0x122;
    private const ushort InventoryFlags = 0x123;
    private const ushort SpellSet = 0x129;
    private const ushort SpellClear = 0x12A;
    private const ushort WeaponSetHand = 0x12B;
    private const ushort WeaponSet = 0x12C;
    private const ushort InventoryValue = 0x130;
    private const ushort ItemRemoved = 0x13E;
    private const ushort ItemPlaced = 0x13F;
    private const ushort ScrollAdded = 0x144;
    private const ushort QuestItemAdded = 0x145;
    private const ushort PlayerRecord = 0x14F;

    /// <summary>0x14F, the client's per-player record (0x4C6030): record +0x30A4..+0x5714, then 100 bytes of stats.</summary>
    private const int PlayerRecordSize = 0x26D4;
    private const int PlayerRecordBase = 0x30A4;

    /// <summary>The second inventory's id (the first one's is the player's slot).</summary>
    private const int SecondInventory = 0x11;

    /// <summary>The messages <see cref="HeroRecord.Apply"/> takes.</summary>
    private static readonly HashSet<ushort> HeroMessages =
        [0x169, 0x16C, 0x16E, 0x16F, 0x11A, 0x11B, 0x11D, 0x11E, 0x161, 0x162, 0x163, 0x17F];

    // Equipment slots the writer leaves out of the item list; the hands' items come with the weapon sets.
    private static readonly HashSet<int> UnsavedSlots = [0xC, 0xD, 0x12];

    private readonly Savegame _save;
    private readonly HeroRecord _hero;
    private readonly int _slot;
    private Inventory _inventory;
    private Inventory _inventory2;
    private byte[]? _playerRecord;

    /// <summary>The types of the items seen in the inventories, for an item moved before the server knew it.</summary>
    private readonly Dictionary<int, uint> _itemTypes = [];

    private CharacterSave(byte[] file, Savegame save, HeroRecord hero, int slot)
    {
        LoadedFile = file;
        _save = save;
        _hero = hero;
        _slot = slot;
        _inventory = new Inventory(save[Savegame.Inventory]!);
        _inventory2 = new Inventory(save[Savegame.Inventory2]!);
    }

    /// <summary>Reads the lobby's data for the player in <paramref name="slot"/>; null if it can't be saved again.</summary>
    public static CharacterSave? FromLobby(ReadOnlySpan<byte> data, int slot)
    {
        if (data.Length < BlobOffset + 4)
        {
            return null;
        }
        var packed = BinaryPrimitives.ReadInt32LittleEndian(data[PreviewSize..]);
        var plain = BinaryPrimitives.ReadUInt32LittleEndian(data[BlobOffset..]);
        // Bit 27 of the plain length marks an XOR-chained blob (CompressMemory); lobbies send zlib.
        if ((plain & 0x08000000) != 0 || packed < 0 || packed > data.Length - BlobOffset - 4)
        {
            return null;
        }
        byte[] file;
        try
        {
            file = Savegame.Inflate(data.Slice(BlobOffset + 4, packed));
        }
        catch (InvalidDataException)
        {
            return null;
        }
        if (Savegame.Parse(file) is not { } save || save[Savegame.HeroSelf] is not { } heroSelf ||
            HeroRecord.Parse(heroSelf) is not { } hero || save[Savegame.Inventory] is null ||
            save[Savegame.Inventory2] is null || save[Savegame.Preview] is not { Length: PreviewSize })
        {
            return null;
        }
        return new CharacterSave(file, save, hero, slot);
    }

    public HeroRecord Hero => _hero;

    /// <summary>The savegame as the lobby sent it.</summary>
    public byte[] LoadedFile { get; }

    /// <summary>The savegame as last written by <see cref="ToLobbyData"/>.</summary>
    public byte[]? SavedFile { get; private set; }

    /// <summary>
    /// A message from the player: its hero's updates and equipment, its inventories (0x122 whole; 0x13F an item
    /// placed, 0x13E removed, 0x123, 0x129, 0x12A, 0x12B, 0x12C, 0x130, 0x144, 0x145 the rest) and its record
    /// (0x14F). <paramref name="typeOf"/> gives an object's type. Returns whether the message was taken.
    /// </summary>
    public bool Observe(ushort type, ReadOnlySpan<byte> body, Func<int, uint?> typeOf)
    {
        if (body.Length < 4)
        {
            return false;
        }
        var first = BinaryPrimitives.ReadInt32LittleEndian(body);
        switch (type)
        {
            case InventoryUpload when (first == _slot || first == SecondInventory) && Inventory.Parse(body[4..]) is { } uploaded:
                foreach (var item in uploaded.Items())
                {
                    _itemTypes[item] = uploaded.TypeOf(item)!.Value;
                }
                if (first == _slot)
                {
                    _inventory = uploaded;
                }
                else
                {
                    _inventory2 = uploaded;
                }
                return true;
            case InventoryFlags when body.Length >= 6 && InventoryOf(first) is { } inventory:
                inventory.SetFlags(BinaryPrimitives.ReadUInt16LittleEndian(body[4..]));
                return true;
            case ItemPlaced when body.Length >= 12 && InventoryOf(U32(body, 2)) is { } inventory:
            {
                var item = first;
                if ((typeOf(item) ?? (_itemTypes.TryGetValue(item, out var known) ? known : null)) is not { } itemType)
                {
                    return false;
                }
                _itemTypes[item] = itemType;
                return inventory.Place(U32(body, 1), item, itemType);
            }
            case ItemRemoved when body.Length >= 12 && InventoryOf(U32(body, 2)) is { } inventory:
                inventory.Remove(U32(body, 1));
                return true;
            case WeaponSetHand when body.Length >= 16 && InventoryOf(first) is { } inventory:
                inventory.SetWeapon(U32(body, 1), U32(body, 2), U32(body, 3));
                return true;
            case WeaponSet when body.Length >= 16 && InventoryOf(first) is { } inventory:
                inventory.SetWeapon(U32(body, 1), 0, U32(body, 2));
                inventory.SetWeapon(U32(body, 1), 1, U32(body, 3));
                return true;
            case SpellSet when body.Length >= 32 && InventoryOf(first) is { } inventory:
            {
                Span<byte> entry = stackalloc byte[20];
                BinaryPrimitives.WriteUInt16LittleEndian(entry, (ushort)U32(body, 2));
                BinaryPrimitives.WriteUInt16LittleEndian(entry[2..], (ushort)U32(body, 3));
                body.Slice(16, 16).CopyTo(entry[4..]);
                inventory.SetSpell(U32(body, 1), entry);
                return true;
            }
            case SpellClear when body.Length >= 8 && InventoryOf(first) is { } inventory:
                inventory.SetSpell(U32(body, 1), stackalloc byte[20]);
                return true;
            case InventoryValue when body.Length >= 8:
                _inventory.SetValue(U32(body, 1), (ushort)first);
                return true;
            case ScrollAdded:
                _inventory.AddScroll((uint)first);
                return true;
            case QuestItemAdded when body.Length >= 8:
                // The original adds it to the player's team as well (0x475AA0); each member's client reports its own.
                _inventory.AddQuestItem((uint)first, (uint)U32(body, 1));
                return true;
            case PlayerRecord when body.Length == PlayerRecordSize:
                _playerRecord = body.ToArray();
                return true;
            default:
                return first == _slot && HeroMessages.Contains(type) && _hero.Apply(type, body);
        }
    }

    /// <summary>
    /// The data to store at the lobby, in the layout the lobby sends: preview, i32 zlib length, u32 plain length,
    /// zlib. <paramref name="objects"/> gives an object's type and its latest network data (from 0xFEEDF00D).
    /// </summary>
    public byte[] ToLobbyData(Func<int, (uint Type, byte[] Data)?> objects)
    {
        var preview = BuildPreview(objects);
        _save[Savegame.HeroSelf] = _hero.ToArray();
        _save[Savegame.Inventory] = [HeroRecord.SavedSlot, 0, .. _inventory.Data.AsSpan(2)];
        _save[Savegame.Inventory2] = _inventory2.Data;
        _save[Savegame.HeroItems] = BuildItems(objects);
        _save[Savegame.Preview] = preview;
        if (_playerRecord is not null)
        {
            _save[Savegame.HeroData3] = BuildHeroData3(_save[Savegame.HeroData3] ?? []);
            _save[Savegame.HeroStats] = _playerRecord[(PlayerRecordSize - 100)..];
        }
        var file = _save.ToArray();
        // What the loader needs must read back; a savegame that doesn't is not sent.
        if (Savegame.Parse(file) is not { } check || check[Savegame.HeroSelf] is not { } hero ||
            HeroRecord.Parse(hero) is null || check[Savegame.Inventory] is null || check[Savegame.Preview] is not { Length: PreviewSize })
        {
            throw new InvalidDataException("the written savegame does not read back");
        }
        SavedFile = file;
        var packed = Savegame.Deflate(file);
        var data = new byte[BlobOffset + 4 + packed.Length];
        preview.CopyTo(data, 0);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(PreviewSize), packed.Length);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(BlobOffset), file.Length);
        packed.CopyTo(data, BlobOffset + 4);
        return data;
    }

    private static int U32(ReadOnlySpan<byte> body, int index) => BinaryPrimitives.ReadInt32LittleEndian(body[(4 * index)..]);

    /// <summary>The player's inventory with that id: its slot for the main one, 0x11 for the second.</summary>
    private Inventory? InventoryOf(int id) => id == _slot ? _inventory : id == SecondInventory ? _inventory2 : null;

    /// <summary>
    /// HeroData1 (0xC8, saveHero's order): u32 count, then per item u32 type and the item in save format, or u32 0:
    /// the two inventories' grids, the equipped slots, the mount and what it wears (its empty slots are left out,
    /// 0x46F0EF), the weapon sets.
    /// </summary>
    private byte[] BuildItems(Func<int, (uint Type, byte[] Data)?> objects)
    {
        var list = new List<int>();
        list.AddRange(_inventory.Items());
        list.AddRange(_inventory2.Items());
        var wearers = new Dictionary<int, int>();
        var slots = _hero.EquipmentSlots;
        for (var s = 0; s < slots.Length; s++)
        {
            wearers[slots[s]] = HeroRecord.SavedSlot;
            if (!UnsavedSlots.Contains(s))
            {
                list.Add(slots[s]);
            }
        }
        if (_hero.Mount != 0 && objects(_hero.Mount) is { } mount)
        {
            list.Add(_hero.Mount);
            foreach (var worn in (HeroRecord.EquipmentOf(mount.Data) ?? [])[..0x12].Where(i => i != 0))
            {
                list.Add(worn);
                wearers[worn] = _hero.Mount;
            }
        }
        // Of these only the set in use is worn: the hands' slots 0xC and 0xD.
        list.AddRange(_inventory.WeaponSetItems());
        using var result = new MemoryStream();
        result.Write(BitConverter.GetBytes(list.Count));
        foreach (var reference in list)
        {
            if (reference != 0 && objects(reference) is { } item &&
                (ItemFormat.ToSave(item.Data, wearers.GetValueOrDefault(reference)) ?? HeroRecord.CreatureToSave(item.Data)) is { } saved)
            {
                result.Write(BitConverter.GetBytes(item.Type));
                result.Write(saved);
            }
            else
            {
                result.Write(BitConverter.GetBytes(0));
            }
        }
        return result.ToArray();
    }

    /// <summary>
    /// The character preview (0xC3, built by 0x46E500), from the old one: level, class, the equipped items' types,
    /// completions and deaths from the player record, 0x20 (Closed Net), the number of items in the inventory grid,
    /// experience and gold. Name, creation date and hardcore stay.
    /// </summary>
    private byte[] BuildPreview(Func<int, (uint Type, byte[] Data)?> objects)
    {
        var p = (byte[])_save[Savegame.Preview]!.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(p, _hero.Level);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(4), _hero.Type);
        BinaryPrimitives.WriteInt32LittleEndian(p.AsSpan(0x88), 0x13);
        var slots = _hero.EquipmentSlots;
        for (var s = 0; s < 24; s++)
        {
            var type = s < 18 && slots[s] != 0 && objects(slots[s]) is { } item ? item.Type : 0u;
            BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(0x8C + 4 * s), type);
        }
        if (_playerRecord is not null)
        {
            _playerRecord.AsSpan(0x5704 - PlayerRecordBase, 5).CopyTo(p.AsSpan(0xED));
            p[0xF9] = (byte)Math.Min(Record(0x56F4), 255u);
        }
        p[0xFA] = 0x20;
        p[0xFB] = (byte)Math.Min(_inventory.Items().Count, 255);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(0xFC), _hero.Experience);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(0x100), _hero.Gold);
        return p;
    }

    /// <summary>
    /// HeroData3 (0xC4, 0x40 bytes) from the player record: deaths, kills, seconds since the last death, a u16, play
    /// time in hours, minutes and seconds; then the creation date of the old one.
    /// </summary>
    private byte[] BuildHeroData3(byte[] old)
    {
        var c4 = new byte[0x40];
        uint[] values =
        [
            Record(0x56F4), Record(0x56F0), Record(0x570C) / 1000, Record(0x5710) & 0xFFFF, Record(0x56F8),
            Record(0x56FC), Record(0x5700) / 1000,
        ];
        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(c4.AsSpan(4 * i), values[i]);
        }
        if (old.Length >= 0x20)
        {
            old.AsSpan(0x1C, 4).CopyTo(c4.AsSpan(0x1C));
        }
        return c4;
    }

    /// <summary>A u32 of the player record, by its offset in the original's record.</summary>
    private uint Record(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(_playerRecord.AsSpan(offset - PlayerRecordBase));
}
