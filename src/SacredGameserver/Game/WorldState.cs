using System.Buffers.Binary;
using System.Text;

namespace SacredGameserver.Game;

/// <summary>
/// The world's state as the original keeps it (the quest and trigger manager 0x5CC3E8 and its tables): set from the
/// uploads 0x1B1..0x1B4 of any loading client, changed by the trigger messages, and serialized for a player entering
/// the world (0x4D2510, 0x4D1470, 0x4D1FD0, 0x4D1AB0). Each message starts with ten u32 counts; most sections are
/// arrays of fixed-size records, replaced by an upload whose count isn't 0 and kept otherwise. Records are kept as
/// the bytes they travel as.
/// </summary>
public sealed class WorldState
{
    private const int HeaderSize = 40;

    // 0x1B1 (0x4D0AE0): three fixed blocks, then sections 1..7; the quests' hunt lists (sections 8..10) are kept by
    // HuntLists.
    private byte[]? _block1;
    private byte[]? _block2;
    private byte[]? _factions;
    private List<byte[]> _quests1 = [];
    private SortedDictionary<uint, byte[]> _map1 = [];
    private List<byte[]> _records1C = [];
    private List<byte[]> _variables = [];
    private List<byte[]> _records1E = [];
    private SortedDictionary<uint, byte[]> _map1F = [];
    private readonly List<byte[]> _triggers = [];

    // 0x1B2 (0x4CF6B0)
    private SortedDictionary<byte[], byte[]> _named = new(NameOrder.Instance);
    private List<byte[]> _baseTriggers = [];
    private readonly SortedDictionary<int, byte[]> _sectorRecords = [];
    private List<byte[]> _deaths = [];
    private List<byte[]> _nameRefs = [];
    private List<byte[]> _records2F = [];
    private List<byte[]> _spawns = [];

    // 0x1B3 (0x4D0410)
    private SortedDictionary<uint, byte[]> _map3A = [];
    private List<byte[]> _questEntries = [];
    private SortedDictionary<uint, uint> _pairs = [];
    private List<byte[]> _records3D = [];
    private List<byte[]> _records3E = [];
    private List<byte[]> _mouseOvers3 = [];
    private readonly SortedDictionary<uint, uint> _nameHashes = [];

    // 0x1B4 (0x4CFD50)
    private List<byte[]> _records4A = [];
    private List<byte[]> _pools = [];
    private List<byte[]> _mapIcons = [];
    private List<byte[]> _records4D = [];
    private List<byte[]> _mouseOvers4 = [];
    private List<byte[]> _quests = [];
    private List<byte[]> _records4G = [];
    private readonly byte[] _table4 = new byte[128];

    private readonly HashSet<ushort> _uploaded = [];

    public const int FactionCount = 256;
    private const int FactionSize = 24;
    private const int TriggerSize = 20;
    private const uint TriggerMagic = 0xDEAFFEED;

    /// <summary>Whether a client uploaded that message yet; the server only answers with what it has.</summary>
    public bool Has(ushort type) => _uploaded.Contains(type);

    public void Clear()
    {
        _uploaded.Clear();
        _block1 = _block2 = _factions = null;
        _named.Clear();
        foreach (var list in new[] { _quests1, _records1C, _variables, _records1E, _baseTriggers, _deaths, _nameRefs,
            _records2F, _spawns, _questEntries, _records3D, _records3E, _mouseOvers3, _records4A, _pools, _mapIcons,
            _records4D, _mouseOvers4, _quests, _records4G, _triggers })
        {
            list.Clear();
        }
        _map1.Clear();
        _map1F.Clear();
        _map3A.Clear();
        _pairs.Clear();
        _sectorRecords.Clear();
        _nameHashes.Clear();
        Array.Clear(_table4);
    }

    /// <summary>
    /// A client's upload. Returns the {sector, flags} pairs of a 0x1B4, which only change the sector table (0x400:
    /// its scripts ran, 0x800: the uploader has it loaded); false if the message is cut short, which changes nothing.
    /// </summary>
    public bool Read(ushort type, byte[] body, out List<(int Sector, uint Flags)> sectorFlags)
    {
        sectorFlags = [];
        try
        {
            var r = new Reader(body);
            var h = new uint[10];
            for (var i = 0; i < h.Length; i++)
            {
                h[i] = r.U32();
            }
            switch (type)
            {
                case 0x1B1:
                    Read1B1(r, h);
                    break;
                case 0x1B2:
                    Read1B2(r, h);
                    break;
                case 0x1B3:
                    Read1B3(r, h);
                    break;
                case 0x1B4:
                    sectorFlags = Read1B4(r, h);
                    break;
                default:
                    return false;
            }
        }
        catch (EndOfStreamException)
        {
            return false;
        }
        _uploaded.Add(type);
        return true;
    }

    private void Read1B1(Reader r, uint[] h)
    {
        var block1 = r.Bytes(0x80);
        var block2 = r.Bytes(0x2198);
        var factions = r.Bytes(FactionCount * FactionSize);
        var quests = r.Records(h[0], 368);
        var map1 = h[1] != 0 ? r.Map(h[1], 8) : null;
        var records1C = r.Records(h[2], 16);
        var variables = r.Records(h[3], 36);
        var records1E = r.Records(h[4], 16);
        var map1F = h[5] != 0 ? r.Map(h[5], 32) : null;
        var triggers = r.Records(h[6], TriggerSize);

        (_block1, _block2, _factions) = (block1, block2, factions);
        Replace(ref _quests1, quests);
        _map1 = map1 ?? _map1;
        Replace(ref _records1C, records1C);
        Replace(ref _variables, variables);
        Replace(ref _records1E, records1E);
        _map1F = map1F ?? _map1F;
        // The trigger table only grows; the upload overwrites its first entries (0x4C0580, 0x475820).
        for (var i = 0; i < triggers.Count; i++)
        {
            if (i < _triggers.Count)
            {
                _triggers[i] = triggers[i];
            }
            else
            {
                _triggers.Add(triggers[i]);
            }
        }
    }

    private void Read1B2(Reader r, uint[] h)
    {
        var named = new SortedDictionary<byte[], byte[]>(NameOrder.Instance);
        for (var i = 0u; i < h[0]; i++)
        {
            var start = r.Offset;
            r.Skip(0x80);
            r.List(4);
            var record = r.From(start);
            named.TryAdd(record[..0x80], record);
        }
        var baseTriggers = r.Records(h[1], 0x80);
        var sectors = new List<(int, byte[])>();
        for (var i = 0u; i < h[2]; i++)
        {
            var sector = (int)r.U32();
            var start = r.Offset;
            r.List(76);
            sectors.Add((sector, r.From(start)));
        }
        var deaths = r.Records(h[3], 68);
        var nameRefs = r.Records(h[4], 72);
        var records2F = r.Records(h[5], 100);
        var spawns = r.Records(h[6], 60);

        if (named.Count != 0)
        {
            _named = named;
        }
        Replace(ref _baseTriggers, baseTriggers);
        foreach (var (sector, records) in sectors)
        {
            if (SectorMap.IsValid(sector))
            {
                _sectorRecords[sector] = records;
            }
        }
        Replace(ref _deaths, deaths);
        Replace(ref _nameRefs, nameRefs);
        Replace(ref _records2F, records2F);
        Replace(ref _spawns, spawns);
    }

    private void Read1B3(Reader r, uint[] h)
    {
        var map3A = h[0] != 0 ? r.Map(h[0], 4) : null;
        var questEntries = r.Records(h[1], 292);
        SortedDictionary<uint, uint>? pairs = null;
        if (h[2] != 0)
        {
            // A tree, cleared and refilled; a key given twice keeps its first value (0x453750).
            pairs = [];
            for (var i = 0u; i < h[2]; i++)
            {
                pairs.TryAdd(r.U32(), r.U32());
            }
        }
        var records3D = r.Records(h[3], 88);
        var records3E = r.Records(h[4], 280);
        var mouseOvers = r.Records(h[5], 88);
        var hashes = new List<(uint, uint)>();
        for (var i = 0u; i < h[6]; i++)
        {
            hashes.Add((r.U32(), r.U32()));
        }

        _map3A = map3A ?? _map3A;
        Replace(ref _questEntries, questEntries);
        _pairs = pairs ?? _pairs;
        Replace(ref _records3D, records3D);
        Replace(ref _records3E, records3E);
        Replace(ref _mouseOvers3, mouseOvers);
        // Merged, never cleared.
        foreach (var (key, value) in hashes)
        {
            _nameHashes[key] = value;
        }
    }

    private List<(int, uint)> Read1B4(Reader r, uint[] h)
    {
        var records4A = r.Records(h[0], 80);
        var pools = new List<byte[]>();
        for (var i = 0u; i < h[1]; i++)
        {
            var start = r.Offset;
            r.Skip(4 + 64 + 20);
            r.List(4);
            r.List(4);
            r.List(4);
            var n = r.U32();
            for (var j = 0u; j < n; j++)
            {
                r.List(4);
                r.Skip(24);
            }
            pools.Add(r.From(start));
        }
        var mapIcons = r.Records(h[2], 24);
        var records4D = r.Records(h[3], 8);
        var mouseOvers = r.Records(h[4], 88);
        var quests = new List<byte[]>();
        for (var i = 0u; i < h[5]; i++)
        {
            var start = r.Offset;
            ReadQuest(r);
            quests.Add(r.From(start));
        }
        var records4G = r.Records(h[6], 188);
        var sectorFlags = new List<(int, uint)>();
        for (var i = 0u; i < h[7]; i++)
        {
            sectorFlags.Add(((int)r.U32(), r.U32()));
        }
        var table = r.Bytes((int)Math.Min(h[8], (uint)r.Remaining));

        Replace(ref _records4A, records4A);
        Replace(ref _pools, pools);
        Replace(ref _mapIcons, mapIcons);
        Replace(ref _records4D, records4D);
        Replace(ref _mouseOvers4, mouseOvers);
        Replace(ref _quests, quests);
        Replace(ref _records4G, records4G);
        // h8 counts bytes; then every entry's first dword takes entry 0's (0x4D03C8).
        table.AsSpan(0, Math.Min(table.Length, _table4.Length)).CopyTo(_table4);
        for (var i = 1; i < 16; i++)
        {
            _table4.AsSpan(0, 4).CopyTo(_table4.AsSpan(i * 8));
        }
        return sectorFlags;
    }

    /// <summary>A quest record (0x1B4 section 6): 24 bytes, u32 n, n x 44 bytes, u32 m, m x u32.</summary>
    private static void ReadQuest(Reader r)
    {
        r.Skip(24);
        r.List(44);
        r.List(4);
    }

    private static void Replace(ref List<byte[]> list, List<byte[]> upload)
    {
        if (upload.Count != 0)
        {
            list = upload;
        }
    }

    /// <summary>0x1B1 as the original answers 0x1B5 (0x4D2510), the hunt lists' counts in h7..h9 and the lists after.</summary>
    public byte[] Write1B1(HuntLists hunt)
    {
        var w = new Writer();
        w.Header(_quests1.Count, _map1.Count, _records1C.Count, _variables.Count, _records1E.Count, _map1F.Count,
            _triggers.Count, hunt.Count(0), hunt.Count(1), hunt.Count(2));
        w.Bytes(_block1 ?? new byte[0x80]);
        w.Bytes(_block2 ?? new byte[0x2198]);
        w.Bytes(_factions ?? new byte[FactionCount * FactionSize]);
        w.Records(_quests1);
        w.Map(_map1);
        w.Records(_records1C);
        w.Records(_variables);
        w.Records(_records1E);
        w.Map(_map1F);
        w.Records(_triggers);
        for (var i = 0; i < 3; i++)
        {
            w.Bytes(hunt.List(i));
        }
        return w.ToArray();
    }

    /// <summary>
    /// 0x1B2 as the original answers 0x1B5 (0x4D1470): the sectors with records in ascending order, h7 = 10 and after
    /// the sections the first ten entries of the region kill table.
    /// </summary>
    public byte[] Write1B2(RegionKills regions)
    {
        var w = new Writer();
        var sectors = _sectorRecords.Where(s => BinaryPrimitives.ReadUInt32LittleEndian(s.Value) != 0).ToList();
        w.Header(_named.Count, _baseTriggers.Count, sectors.Count, _deaths.Count, _nameRefs.Count, _records2F.Count,
            _spawns.Count, RegionKills.TableEntries, 0, 0);
        w.Records([.. _named.Values]);
        w.Records(_baseTriggers);
        foreach (var (sector, records) in sectors)
        {
            w.U32((uint)sector);
            w.Bytes(records);
        }
        w.Records(_deaths);
        w.Records(_nameRefs);
        w.Records(_records2F);
        w.Records(_spawns);
        w.Bytes(regions.Table());
        return w.ToArray();
    }

    /// <summary>0x1B3 as the original answers 0x1B5 (0x4D1FD0): of each quest entry only its dword at +0x120.</summary>
    public byte[] Write1B3()
    {
        var w = new Writer();
        w.Header(_map3A.Count, _questEntries.Count, _pairs.Count, _records3D.Count, _records3E.Count, _mouseOvers3.Count,
            _nameHashes.Count, 0, 0, 0);
        w.Map(_map3A);
        foreach (var entry in _questEntries)
        {
            w.Bytes(entry.AsSpan(0x120, 4));
        }
        foreach (var (key, value) in _pairs)
        {
            w.U32(key);
            w.U32(value);
        }
        w.Records(_records3D);
        w.Records(_records3E);
        w.Records(_mouseOvers3);
        foreach (var (key, value) in _nameHashes)
        {
            w.U32(key);
            w.U32(value);
        }
        return w.ToArray();
    }

    /// <summary>0x1B4 as the original answers 0x1B5 (0x4D1AB0): no sector flags, then the 128-byte table.</summary>
    public byte[] Write1B4()
    {
        var w = new Writer();
        w.Header(_records4A.Count, _pools.Count, _mapIcons.Count, _records4D.Count, _mouseOvers4.Count, _quests.Count,
            _records4G.Count, 0, _table4.Length, 0);
        w.Records(_records4A);
        w.Records(_pools);
        w.Records(_mapIcons);
        w.Records(_records4D);
        w.Records(_mouseOvers4);
        w.Records(_quests);
        w.Records(_records4G);
        w.Bytes(_table4);
        return w.ToArray();
    }

    /// <summary>
    /// A trigger message changes the state (main loop 0x4C79AE..0x4C8151; the trigger manager 0x6341A8). Returns
    /// false for a type this server doesn't apply.
    /// </summary>
    public bool Apply(ushort type, ReadOnlySpan<byte> body)
    {
        try
        {
            switch (type)
            {
                case 0x15D:
                    // {u32 index, 188-byte record} (0x4E0710: grown to index + 1).
                    SetAt(_records4G, Index(body), body.Slice(4, 188), grow: 1);
                    return true;
                case 0x185 or 0x186 when body.Length >= 8 && _factions is not null:
                {
                    // Faction flags set / cleared (0x477F10, 0x477F30): entry[index & 0xFF] +8.
                    var flags = _factions.AsSpan((body[0] & 0xFF) * FactionSize + 8, 4);
                    var value = BinaryPrimitives.ReadUInt32LittleEndian(flags);
                    var change = BinaryPrimitives.ReadUInt32LittleEndian(body[4..]);
                    BinaryPrimitives.WriteUInt32LittleEndian(flags, type == 0x185 ? value | change : value & ~change);
                    return true;
                }
                case 0x187 or 0x188 when body.Length >= 12 && _factions is not null:
                    ChangeFaction(type == 0x188, body);
                    return true;
                case 0x1AE:
                {
                    // {u32 id, u32 flags, u32 state, char name[]} (0x4C79AE): the trigger is put into the table at its
                    // id, grown with empty entries if needed (id 0: at the end, with that id), and named. Its state
                    // machine then runs on a copy only, so the entry keeps what the message says.
                    var id = BinaryPrimitives.ReadUInt32LittleEndian(body);
                    var flags = BinaryPrimitives.ReadUInt16LittleEndian(body[4..]);
                    var state = BinaryPrimitives.ReadUInt16LittleEndian(body[8..]);
                    var name = CString(body[12..]);
                    if (id == 0)
                    {
                        id = (uint)_triggers.Count;
                        _triggers.Add(NewTrigger(id, flags, state));
                    }
                    else
                    {
                        while (_triggers.Count <= id)
                        {
                            _triggers.Add(NewTrigger(0, 0, 0));
                        }
                        _triggers[(int)id] = NewTrigger(id, flags, state);
                    }
                    RegisterName(name, id, 0);
                    return true;
                }
                case 0x1AF or 0x1B0:
                {
                    // TRIGGER_RESETSTATE / TRIGGER_SETSTATE {u32 id, u32 value} (0x4C7BB0, 0x4C7B08), for an entry that
                    // has that id.
                    var id = BinaryPrimitives.ReadUInt32LittleEndian(body);
                    var value = BinaryPrimitives.ReadUInt16LittleEndian(body[4..]);
                    if (id < _triggers.Count && TriggerId(_triggers[(int)id]) == id)
                    {
                        if (type == 0x1B0)
                        {
                            SetState(_triggers[(int)id], value);
                        }
                        else
                        {
                            ResetState(_triggers[(int)id], value);
                        }
                    }
                    return true;
                }
                case 0x1B7:
                {
                    // TRIGGER_INSERT_TRGNAMENUMREF {u32 ref, char name[]} (0x496CD0).
                    var reference = BinaryPrimitives.ReadUInt32LittleEndian(body);
                    var name = CString(body[4..]);
                    if (reference != 0 && name.Length > 0)
                    {
                        RegisterName(name, uint.MaxValue, reference);
                    }
                    return true;
                }
                case 0x1B8 when body.Length >= 0x70:
                    UpdateQuest(body);
                    return true;
                case 0x1BE when body.Length >= 8:
                    SetQuestAndPool(body);
                    return true;
                case 0x1C5 when body.Length >= 44:
                    ChangeEntries(body);
                    return true;
                case 0x1D1 when body.Length >= 4:
                    AddToNamed(body);
                    return true;
                case 0x1C1 when body.Length >= 4:
                    // {u32 ref}: the creature died (0x44D470 with a creature's records).
                    OnDeath(BinaryPrimitives.ReadUInt32LittleEndian(body), creature: true);
                    return true;
                case 0x18F when body.Length >= 20 && BinaryPrimitives.ReadUInt32LittleEndian(body[4..]) == 0:
                    ChangeGroup(BinaryPrimitives.ReadUInt32LittleEndian(body[8..]), BinaryPrimitives.ReadUInt32LittleEndian(body[12..]),
                        BinaryPrimitives.ReadUInt32LittleEndian(body[16..]));
                    return true;
                case 0x1B9:
                    // TRIGGER_INSERT_QUEST {u32 ref, quest record} (0x496E70), for an object that exists.
                    _quests.Add(body[4..(4 + QuestLength(body[4..]))].ToArray());
                    return true;
                case 0x1BA:
                    // TRIGGER_UPDATE_QUESTENTRY {u32 index, 292 bytes} (0x497200: grown by 0x20).
                    SetAt(_questEntries, Index(body), body.Slice(4, 292), grow: 0x20);
                    return true;
                case 0x1BB:
                    // {u32 index, pool record} (0x497740).
                    SetAt(_pools, Index(body), body[4..(4 + PoolLength(body[4..]))], grow: 1, empty: EmptyPool);
                    return true;
                case 0x1BC:
                    // NW_TRIGGER_UPDATE_QUESTDB {u32 index, quest record} (0x497430: grown by 0x20).
                    SetAt(_quests, Index(body), body[4..(4 + QuestLength(body[4..]))], grow: 0x20, empty: EmptyQuest);
                    return true;
                case 0x1BD:
                    // {u32 index, 368 bytes} (0x497650).
                    SetAt(_quests1, Index(body), body.Slice(4, 368), grow: 1);
                    return true;
                case 0x1BF:
                {
                    // {i32 index, 100 bytes} (0x496D20): -1 appends, an index past the end is ignored.
                    var index = BinaryPrimitives.ReadInt32LittleEndian(body);
                    var record = body.Slice(4, 100).ToArray();
                    if (index == -1)
                    {
                        _records2F.Add(record);
                    }
                    else if (index >= 0 && index < _records2F.Count)
                    {
                        _records2F[index] = record;
                    }
                    return true;
                }
                case 0x1C0:
                {
                    // {u32 id, char name[]} (0x496DB0): the last record with that id and name goes.
                    var id = BinaryPrimitives.ReadUInt32LittleEndian(body);
                    var name = CString(body[4..]).ToArray();
                    var i = _records2F.FindLastIndex(r => BinaryPrimitives.ReadUInt32LittleEndian(r) == id && CString(r.AsSpan(4)).SequenceEqual(name));
                    if (i >= 0)
                    {
                        _records2F.RemoveAt(i);
                    }
                    return true;
                }
                case 0x1C2:
                    // TRIGGER_INSERT_DEATH, a 68-byte record (0x497C40).
                    _deaths.Add(body[..68].ToArray());
                    return true;
                case 0x1C6:
                    // TRIGGER_INSERT_VARIS, a 36-byte record (0x497D30).
                    _variables.Add(body[..36].ToArray());
                    return true;
                case 0x1C7:
                    // {u32 index, 36 bytes} (0x497DA0: grown by 0x20).
                    SetAt(_variables, Index(body), body.Slice(4, 36), grow: 0x20);
                    return true;
                case 0x1C8:
                    // {u32 index, 80 bytes} (0x497ED0: grown by 0x20).
                    SetAt(_records4A, Index(body), body.Slice(4, 80), grow: 0x20);
                    return true;
                case 0x1C9:
                    // {u32 v}: the first dword of all 16 entries of the table.
                    for (var i = 0; i < 16; i++)
                    {
                        body[..4].CopyTo(_table4.AsSpan(i * 8));
                    }
                    return true;
                case 0x1CB:
                    // TRIGGER_INSERT_MAPICON, a 24-byte record (0x4980C0).
                    _mapIcons.Add(body[..24].ToArray());
                    return true;
                case 0x1CE:
                {
                    // {u32 n, u32 value, {u32 x, u32 y, u32 z}[100]} (0x44D0E0): each of the first n (100 at most) sets
                    // its key ((x << 14 | y) << 4 | (z < 2 ? 0 : z)) to the value; one that has it already ends the run.
                    var count = Math.Min(BinaryPrimitives.ReadInt32LittleEndian(body), 100);
                    var value = BinaryPrimitives.ReadUInt32LittleEndian(body[4..]);
                    for (var i = 0; i < count; i++)
                    {
                        var entry = body.Slice(8 + i * 12, 12);
                        var z = BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
                        var key = ((BinaryPrimitives.ReadUInt32LittleEndian(entry) << 14 | BinaryPrimitives.ReadUInt32LittleEndian(entry[4..])) << 4) |
                            (z < 2 ? 0 : z);
                        if (_pairs.TryGetValue(key, out var known) && known == value)
                        {
                            break;
                        }
                        _pairs[key] = value;
                    }
                    return true;
                }
                case 0x1CF:
                    // TRIGGER_INSERT_SPAWNRENEW, a 60-byte record (0x498420).
                    _spawns.Add(body[..60].ToArray());
                    return true;
                case 0x1D0:
                {
                    // TRIGGER_INSERT_MOUSEOVER, an 88-byte record keyed by its u16 +0, +2, +4 (0x498280): appended to
                    // each of its two lists that lacks the key.
                    var record = body[..88].ToArray();
                    foreach (var list in new[] { _mouseOvers4, _mouseOvers3 })
                    {
                        if (!list.Any(r => r.AsSpan(0, 6).SequenceEqual(record.AsSpan(0, 6))))
                        {
                            list.Add(record);
                        }
                    }
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or EndOfStreamException)
        {
            // Too short: the original reads past the message; nothing changes here.
            return true;
        }
        return false;
    }

    /// <summary>
    /// 0x187 / 0x188 {u32 faction, u32 field, u32 value}: a faction's value is set / raised (0x477900, 0x4779E0),
    /// the value taken as an unsigned integer. Field 1 is the attitude (+2, a signed byte): set, it is cut at 127 and
    /// also sets +0xC to 1 + 128 / value; raised, anything outside -127..127 becomes 127. Fields 2..4 are the floats
    /// +0xC, +0x10, +0x14.
    /// </summary>
    private void ChangeFaction(bool add, ReadOnlySpan<byte> body)
    {
        var entry = _factions.AsSpan((body[0] & 0xFF) * FactionSize, FactionSize);
        var field = BinaryPrimitives.ReadUInt16LittleEndian(body[4..]);
        var value = (float)BinaryPrimitives.ReadUInt32LittleEndian(body[8..]);
        switch (field)
        {
            case 1 when add:
            {
                var raised = (int)((sbyte)entry[2] + value);
                entry[2] = (byte)(raised is < -127 or > 127 ? 127 : raised);
                break;
            }
            case 1:
                value = Math.Min(value, 127f);
                entry[2] = (byte)(sbyte)(int)value;
                BinaryPrimitives.WriteSingleLittleEndian(entry[0xC..], 1f / (value / 128f) + 1f);
                break;
            case 2 or 3 or 4:
            {
                var at = entry[(0xC + (field - 2) * 4)..];
                BinaryPrimitives.WriteSingleLittleEndian(at, add ? BinaryPrimitives.ReadSingleLittleEndian(at) + value : value);
                break;
            }
        }
    }

    // A trigger table entry as 0x1B1 carries it: u32 0xDEAFFEED, u32 id, u16 flags (+4), u16 state (+0xA), u32 (+6,
    // the object its script acts on), u32 (+0xC).
    private const int TriggerIdAt = 4;
    private const int TriggerFlagsAt = 8;
    private const int TriggerStateAt = 10;
    private const int TriggerTimeAt = 16;

    // State bits: 0x8000 holds the trigger, 0x4000 locks it after it fired, until a value with that bit resets it.
    private const ushort TriggerHeld = 0x8000;
    private const ushort TriggerLocked = 0x4000;

    /// <summary>Flags (+4) of a trigger that fires on its first bit and then locks itself.</summary>
    private const ushort TriggerFires = 0x44;

    private static byte[] NewTrigger(uint id, ushort flags, ushort state)
    {
        var entry = new byte[TriggerSize];
        BinaryPrimitives.WriteUInt32LittleEndian(entry, TriggerMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(TriggerIdAt), id);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(TriggerFlagsAt), flags);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(TriggerStateAt), state);
        return entry;
    }

    private static uint TriggerId(byte[] entry) => BinaryPrimitives.ReadUInt32LittleEndian(entry.AsSpan(TriggerIdAt));

    private static ushort State(byte[] entry) => BinaryPrimitives.ReadUInt16LittleEndian(entry.AsSpan(TriggerStateAt));

    private static void SetStateField(byte[] entry, int state) =>
        BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(TriggerStateAt), (ushort)state);

    private static bool Fires(byte[] entry) =>
        (BinaryPrimitives.ReadUInt16LittleEndian(entry.AsSpan(TriggerFlagsAt)) & TriggerFires) != 0;

    /// <summary>
    /// cTrigger::setState (0x4754C0): a value with 0x8000 holds the trigger first; a held trigger ignores bit 0, a
    /// locked one everything; a plain one takes the value's bits; one that fires does so only from state 0 on a
    /// value with bit 0, taking the value and locking. Firing also schedules its script and an event a second later,
    /// neither of which changes the server's table.
    /// </summary>
    private static void SetState(byte[] entry, ushort value)
    {
        int state = State(entry);
        if ((value & TriggerHeld) != 0)
        {
            state |= TriggerHeld;
            SetStateField(entry, state);
        }
        if ((state & TriggerHeld) != 0 && (value & 1) != 0 || (state & TriggerLocked) != 0)
        {
            return;
        }
        if (!Fires(entry))
        {
            SetStateField(entry, state | value);
            return;
        }
        if (state != 0 || (value & 1) == 0)
        {
            return;
        }
        BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(TriggerTimeAt), 0);
        SetStateField(entry, state | value | TriggerLocked);
    }

    /// <summary>
    /// cTrigger::resetState (0x475650): a value with 0x8000 or 0x4000 releases or unlocks first; a held or locked
    /// trigger doesn't change further; a plain one loses the value's bits; one that fires does so only when bit 0 is
    /// set, on a value with bit 0, losing the value's bits and locking.
    /// </summary>
    private static void ResetState(byte[] entry, ushort value)
    {
        int state = State(entry);
        if ((value & TriggerHeld) != 0)
        {
            state &= ~TriggerHeld;
        }
        if ((value & TriggerLocked) != 0)
        {
            state &= ~TriggerLocked;
        }
        SetStateField(entry, state);
        if ((state & (TriggerHeld | TriggerLocked)) != 0)
        {
            return;
        }
        if (!Fires(entry))
        {
            SetStateField(entry, state & ~value);
            return;
        }
        if ((state & 1) == 0 || (value & 1) == 0)
        {
            return;
        }
        SetStateField(entry, (state | TriggerLocked) & ~value);
    }

    /// <summary>The trigger table entry an object refers to (0x4D41F0): its id and state, null past the table.</summary>
    public (uint Id, ushort State)? Trigger(int index) =>
        index >= 0 && index < _triggers.Count ? (TriggerId(_triggers[index]), State(_triggers[index])) : null;

    /// <summary>
    /// A create (0x16E, 0x16F) read into a cObject3D (0x418E30; not effects and arrows, whose classes skip it) sets the
    /// name hash at data +37 to the data's ref when the hash isn't the data's type (0x44DAB0). The object data has to
    /// carry both headers, 0xFEEDF00D and, at +41, 0xF00DFACE.
    /// </summary>
    public void RegisterCreate(ushort type, ReadOnlySpan<byte> body)
    {
        var at = type == WorldCache.CreatePos ? 24 : 8;
        if (body.Length < at + 45 || ObjectTypes.IsEffectOrArrow(BinaryPrimitives.ReadUInt32LittleEndian(body[4..])))
        {
            return;
        }
        var data = body[at..];
        if (BinaryPrimitives.ReadUInt32LittleEndian(data) != 0xFEEDF00D || BinaryPrimitives.ReadUInt32LittleEndian(data[41..]) != 0xF00DFACE)
        {
            return;
        }
        var hash = BinaryPrimitives.ReadUInt32LittleEndian(data[37..]);
        if (hash != BinaryPrimitives.ReadUInt32LittleEndian(data[8..]))
        {
            _nameHashes[hash] = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        }
    }

    /// <summary>
    /// An object leaves the server's copy (0x46B3A0, 0x44CC00). A cObject3D's ref leaves its sector's list in 0x1B3's
    /// map (key 0xFFFF0000 | sector); unless it is flagged 0x90000000 its name hash goes (data +37, or the type's
    /// default name when 0); an open chest's or a creature's death records go (OnDeath); its entries go from its
    /// quest's (data +101) list of 44-byte entries and from 0x1B1's map of 8-byte entries; a creature leaves its
    /// group (data +225). <paramref name="created"/> is the type it was created with, which chose its class;
    /// <paramref name="type"/> its type now.
    /// </summary>
    public void Remove(uint reference, uint created, uint type, ReadOnlySpan<byte> data)
    {
        if (data.Length < 121 || ObjectTypes.IsEffectOrArrow(created) || BinaryPrimitives.ReadUInt32LittleEndian(data) != 0xFEEDF00D ||
            BinaryPrimitives.ReadUInt32LittleEndian(data[41..]) != 0xF00DFACE)
        {
            return;
        }
        var flags = BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
        ChangeGroup(1, 0xFFFF0000 | BinaryPrimitives.ReadUInt16LittleEndian(data[16..]), reference);
        if ((flags & 0x90000000) == 0)
        {
            var hash = BinaryPrimitives.ReadUInt32LittleEndian(data[37..]);
            _nameHashes.Remove(hash != 0 ? hash : ObjectTypes.DefaultName(type));
        }
        if (ObjectTypes.IsChest(type) && (flags & WorldCache.Open) != 0)
        {
            OnDeath(reference, creature: false);
        }
        else if (ObjectTypes.IsCreature(type))
        {
            OnDeath(reference, creature: true);
        }
        var quest = BinaryPrimitives.ReadInt16LittleEndian(data[101..]);
        if (quest >= 0 && quest < _quests.Count)
        {
            _quests[quest] = WithoutQuestEntry(_quests[quest], reference);
        }
        foreach (var key in _map1.Keys.ToList())
        {
            _map1[key] = WithoutEntries(_map1[key], reference);
        }
        if (ObjectTypes.IsCreature(created) && data.Length >= 229 && BinaryPrimitives.ReadUInt32LittleEndian(data[121..]) == 0xC0DEF00D &&
            BinaryPrimitives.ReadUInt32LittleEndian(data[225..]) is var group and not 0)
        {
            ChangeGroup(1, group, reference);
        }
    }

    /// <summary>
    /// A quest without its 44-byte entry for <paramref name="reference"/> (the first dword), the last one taking its
    /// place; a list over 10000 entries is emptied instead.
    /// </summary>
    private static byte[] WithoutQuestEntry(byte[] quest, uint reference)
    {
        var count = (int)BinaryPrimitives.ReadUInt32LittleEndian(quest.AsSpan(24));
        var entries = Enumerable.Range(0, count).Select(i => quest.AsSpan(28 + 44 * i, 44).ToArray()).ToList();
        if (count > 10000)
        {
            entries.Clear();
        }
        else if (entries.FindIndex(e => BinaryPrimitives.ReadUInt32LittleEndian(e) == reference) is var i and >= 0)
        {
            entries[i] = entries[^1];
            entries.RemoveAt(count - 1);
        }
        else
        {
            return quest;
        }
        var tail = quest.AsSpan(28 + 44 * count);
        var result = new byte[28 + 44 * entries.Count + tail.Length];
        quest.AsSpan(0, 24).CopyTo(result);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(24), (uint)entries.Count);
        for (var e = 0; e < entries.Count; e++)
        {
            entries[e].CopyTo(result, 28 + 44 * e);
        }
        tail.CopyTo(result.AsSpan(28 + 44 * entries.Count));
        return result;
    }

    /// <summary>
    /// A list {u32 n, n x 8 bytes} of 0x1B1's map without the entries whose first u16 is <paramref name="reference"/>,
    /// the first such taken out each time and the last entry put in its place; a list over 1000 entries is kept.
    /// </summary>
    private static byte[] WithoutEntries(byte[] list, uint reference)
    {
        var count = (int)BinaryPrimitives.ReadUInt32LittleEndian(list);
        var entries = Enumerable.Range(0, count).Select(i => list.AsSpan(4 + 8 * i, 8).ToArray()).ToList();
        if (count > 1000 || !entries.Exists(e => BinaryPrimitives.ReadUInt16LittleEndian(e) == reference))
        {
            return list;
        }
        while (entries.FindIndex(e => BinaryPrimitives.ReadUInt16LittleEndian(e) == reference) is var i and >= 0)
        {
            entries[i] = entries[^1];
            entries.RemoveAt(entries.Count - 1);
        }
        var result = new byte[4 + 8 * entries.Count];
        BinaryPrimitives.WriteUInt32LittleEndian(result, (uint)entries.Count);
        for (var e = 0; e < entries.Count; e++)
        {
            entries[e].CopyTo(result, 4 + 8 * e);
        }
        return result;
    }

    /// <summary>
    /// OnDeath (0x44D470), on 0x1B2's death records {u32 ref, char text[64]}: those of the ref that its death sets off
    /// (a creature's: text without ':' or with "See:"; an item's: "Take:" or "Use:") go, but for "wegw" ones, the
    /// first such taken out each time and the last record put in its place. Over 60000 records, all go.
    /// </summary>
    private void OnDeath(uint reference, bool creature)
    {
        if (_deaths.Count > 60000)
        {
            _deaths.Clear();
            return;
        }
        bool Starts(byte[] record, string prefix) => record.AsSpan(4).StartsWith(Encoding.ASCII.GetBytes(prefix));
        bool Goes(byte[] record) =>
            BinaryPrimitives.ReadUInt32LittleEndian(record) == reference && !Starts(record, "wegw") &&
            (creature ? !CString(record.AsSpan(4)).Contains((byte)':') || Starts(record, "See:") : Starts(record, "Take:") || Starts(record, "Use:"));
        while (_deaths.FindIndex(Goes) is var i and >= 0)
        {
            _deaths[i] = _deaths[^1];
            _deaths.RemoveAt(_deaths.Count - 1);
        }
    }

    /// <summary>
    /// An object with trigger <paramref name="index"/> is used (event 0x21 with no player, 0x418200): with index 0
    /// nothing happens; a held trigger is released, then one with bit 0 is reset and one without set, on bit 0.
    /// </summary>
    public void UseTrigger(int index)
    {
        if (index <= 0 || index >= _triggers.Count)
        {
            return;
        }
        var entry = _triggers[index];
        if ((State(entry) & TriggerHeld) != 0)
        {
            ResetState(entry, TriggerHeld | TriggerLocked);
        }
        if ((State(entry) & 1) != 0)
        {
            ResetState(entry, 1);
        }
        else
        {
            SetState(entry, 1);
        }
    }

    /// <summary>
    /// A name's trigger id and ref (0x44D710), in the 72-byte records {char name[64], u32 id, u32 ref} of 0x1B2: the
    /// first with that name, compared without case, takes the new spelling, the id if it had none (0 or -1; -1 asks
    /// for none) and the ref if it isn't 0; with none, a record is added.
    /// </summary>
    private void RegisterName(ReadOnlySpan<byte> name, uint id, uint reference)
    {
        name = name[..Math.Min(name.Length, 63)];
        foreach (var record in _nameRefs)
        {
            var known = CString(record.AsSpan(0, 64));
            if (known.Length == 0 || !Ascii.EqualsIgnoreCase(known, name))
            {
                continue;
            }
            name.CopyTo(record);
            record[name.Length] = 0;
            var current = BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(0x40));
            if (id != uint.MaxValue && current is 0 or uint.MaxValue)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(0x40), id);
            }
            if (reference != 0)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(0x44), reference);
            }
            return;
        }
        var added = new byte[72];
        name.CopyTo(added);
        BinaryPrimitives.WriteUInt32LittleEndian(added.AsSpan(0x40), id);
        BinaryPrimitives.WriteUInt32LittleEndian(added.AsSpan(0x44), reference);
        _nameRefs.Add(added);
    }

    private static int Index(ReadOnlySpan<byte> body) => (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(body), 0x100000);

    /// <summary>
    /// Sets a record, growing the list first by <paramref name="grow"/> past the index with empty records: zeroed, of
    /// <paramref name="empty"/> bytes for variable-length ones (all counts 0), else of the record's size.
    /// </summary>
    private static void SetAt(List<byte[]> list, int index, ReadOnlySpan<byte> record, int grow, int empty = 0)
    {
        if (index >= list.Count)
        {
            var size = empty != 0 ? empty : record.Length;
            while (list.Count < index + grow)
            {
                list.Add(new byte[size]);
            }
        }
        list[index] = record.ToArray();
    }

    // An empty quest (24 bytes and two empty lists) and pool (88 bytes and four empty lists) as 0x1B4 carries them.
    private const int EmptyQuest = 32;
    private const int EmptyPool = 104;

    // A pool's first list (pool +0x64): its count after the 88 fixed bytes. A quest's last list (quest +0x28): after
    // 24 bytes and the list of 44-byte entries.
    private const int PoolListAt = 88;

    private static int QuestLastListAt(byte[] quest) => 28 + 44 * (int)BinaryPrimitives.ReadUInt32LittleEndian(quest.AsSpan(24));

    /// <summary>A record with the u32 list at <paramref name="at"/> replaced by <paramref name="values"/>.</summary>
    private static byte[] WithList(byte[] record, int at, ReadOnlySpan<uint> values)
    {
        var count = (int)BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(at));
        var tail = record.AsSpan(at + 4 + 4 * count);
        var result = new byte[at + 4 + 4 * values.Length + tail.Length];
        record.AsSpan(0, at).CopyTo(result);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(at), (uint)values.Length);
        for (var i = 0; i < values.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(at + 4 + 4 * i), values[i]);
        }
        tail.CopyTo(result.AsSpan(at + 4 + 4 * values.Length));
        return result;
    }

    private static uint[] ListAt(byte[] record, int at)
    {
        var count = (int)BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(at));
        var values = new uint[count];
        for (var i = 0; i < count; i++)
        {
            values[i] = BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(at + 4 + 4 * i));
        }
        return values;
    }

    /// <summary>
    /// TRIGGER_UPDATE_QUEST {u32 pool, u32 todo[25], u32 n, u32 quest} (0x44C3C0): each of the first n to-dos gets
    /// 0x1000000 added to its entry in the pool's first list and, unless quest is -1, goes to the end of the quest's
    /// last list. The original checks no index.
    /// </summary>
    private void UpdateQuest(ReadOnlySpan<byte> body)
    {
        var pool = BinaryPrimitives.ReadInt32LittleEndian(body);
        var count = Math.Min(BinaryPrimitives.ReadInt32LittleEndian(body[0x68..]), 25);
        var quest = BinaryPrimitives.ReadInt32LittleEndian(body[0x6C..]);
        if (pool < 0 || count <= 0)
        {
            return;
        }
        for (var i = 0; i < count; i++)
        {
            var todo = BinaryPrimitives.ReadUInt32LittleEndian(body[(4 + 4 * i)..]);
            if (pool < _pools.Count)
            {
                var list = ListAt(_pools[pool], PoolListAt);
                if (todo < list.Length)
                {
                    list[todo] += 0x1000000;
                    _pools[pool] = WithList(_pools[pool], PoolListAt, list);
                }
            }
            if (quest != -1 && quest >= 0 && quest < _quests.Count)
            {
                var at = QuestLastListAt(_quests[quest]);
                _quests[quest] = WithList(_quests[quest], at, [.. ListAt(_quests[quest], at), todo]);
            }
        }
    }

    /// <summary>
    /// {u32 index, u32 length, quest record, u32 values[]} (0x497A20): the quest is set (grown to the index), then the
    /// first list of the pool its byte 1 names becomes the values followed by 0x20 zeros.
    /// </summary>
    private void SetQuestAndPool(ReadOnlySpan<byte> body)
    {
        var index = Index(body);
        var length = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(body[4..]), (uint)(body.Length - 8));
        var record = body[8..(8 + QuestLength(body[8..]))];
        SetAt(_quests, index, record, grow: 1, empty: EmptyQuest);
        var pool = record[1];
        var values = new uint[(body.Length - 8 - length) / 4 + 0x20];
        for (var i = 0; i < values.Length - 0x20; i++)
        {
            values[i] = BinaryPrimitives.ReadUInt32LittleEndian(body[(8 + length + 4 * i)..]);
        }
        if (pool < _pools.Count)
        {
            _pools[pool] = WithList(_pools[pool], PoolListAt, values);
        }
    }

    /// <summary>
    /// {u32 add, u32 key, u32 other, u8 entry[32]} (0x44BFC0), on the 0x1B1 map of 32-byte entries. Adding puts the
    /// entry at the end of the key's list and then, if other differs, of other's; a key without a list gets a copy of
    /// one temporary list that collects the entry each time, so a second new key gets it twice. Otherwise, in both
    /// lists, each entry whose first 12 bytes are zero (the empty temporary list it is compared with) is replaced by
    /// the last one, which isn't looked at again, and a list over 65000 entries is emptied.
    /// </summary>
    private void ChangeEntries(ReadOnlySpan<byte> body)
    {
        var add = BinaryPrimitives.ReadUInt32LittleEndian(body) != 0;
        var key = BinaryPrimitives.ReadUInt32LittleEndian(body[4..]);
        var other = BinaryPrimitives.ReadUInt32LittleEndian(body[8..]);
        var entry = body.Slice(12, 32).ToArray();
        var temporary = new List<byte[]>();
        foreach (var k in key == other ? [key] : new[] { key, other })
        {
            var entries = new List<byte[]>();
            var known = _map1F.TryGetValue(k, out var bytes);
            if (known)
            {
                for (var at = 4; at + 32 <= bytes!.Length; at += 32)
                {
                    entries.Add(bytes[at..(at + 32)]);
                }
            }
            if (add)
            {
                if (known)
                {
                    entries.Add(entry);
                }
                else
                {
                    temporary.Add(entry);
                    entries = [.. temporary];
                }
            }
            else if (!known)
            {
                continue;
            }
            else if (entries.Count > 65000)
            {
                entries.Clear();
            }
            else
            {
                for (var i = 0; i < entries.Count; i++)
                {
                    if (entries[i].AsSpan(0, 12).IndexOfAnyExcept((byte)0) < 0)
                    {
                        entries[i] = entries[^1];
                        entries.RemoveAt(entries.Count - 1);
                    }
                }
            }
            var result = new byte[4 + 32 * entries.Count];
            BinaryPrimitives.WriteUInt32LittleEndian(result, (uint)entries.Count);
            for (var i = 0; i < entries.Count; i++)
            {
                entries[i].CopyTo(result, 4 + 32 * i);
            }
            _map1F[k] = result;
        }
    }

    /// <summary>
    /// {u32 slot, u32 0, u32 op, u32 key, u32 ref} (0x498510), on 0x1B3's first map of ref lists: op 0 puts the ref at
    /// the end of the key's list unless it is there (0x44DFF0; a new key gets a list), op 1 takes it out, the last
    /// ref taking its place (0x44E1F0; a list over 1000 refs is emptied instead, an emptied key stays).
    /// </summary>
    private void ChangeGroup(uint op, uint key, uint reference)
    {
        var known = _map3A.TryGetValue(key, out var record);
        var refs = known ? [.. ListAt(record!, 0)] : new List<uint>();
        if (op == 0 && !refs.Contains(reference))
        {
            refs.Add(reference);
        }
        else if (op == 1 && known)
        {
            if (refs.Count > 1000)
            {
                refs.Clear();
            }
            else if (refs.IndexOf(reference) is var i and >= 0)
            {
                refs[i] = refs[^1];
                refs.RemoveAt(refs.Count - 1);
            }
        }
        else
        {
            return;
        }
        _map3A[key] = WithList(record ?? new byte[4], 0, [.. refs]);
    }

    /// <summary>
    /// {u32 ref, char name[127]} (0x44C9E0): the ref goes to the end of the name's list in 0x1B2's first section,
    /// a map ordered by name without case; a new name gets a list of its own.
    /// </summary>
    private void AddToNamed(ReadOnlySpan<byte> body)
    {
        var reference = BinaryPrimitives.ReadUInt32LittleEndian(body);
        var name = new byte[0x80];
        var text = CString(body[4..]);
        text[..Math.Min(text.Length, 0x7F)].CopyTo(name);
        if (_named.TryGetValue(name, out var record))
        {
            _named[name] = WithList(record, 0x80, [.. ListAt(record, 0x80), reference]);
            return;
        }
        var added = new byte[0x80 + 8];
        name.CopyTo(added, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(added.AsSpan(0x80), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(added.AsSpan(0x84), reference);
        _named[name] = added;
    }

    /// <summary>Orders names as the original's tree does: _stricmp of the C strings (ASCII letters folded to lower).</summary>
    private sealed class NameOrder : IComparer<byte[]>
    {
        public static readonly NameOrder Instance = new();

        public int Compare(byte[]? x, byte[]? y)
        {
            var a = CString(x);
            var b = CString(y);
            for (var i = 0; ; i++)
            {
                int ca = i < a.Length ? Lower(a[i]) : 0;
                int cb = i < b.Length ? Lower(b[i]) : 0;
                if (ca != cb || ca == 0)
                {
                    return ca - cb;
                }
            }
        }

        private static byte Lower(byte c) => c is >= (byte)'A' and <= (byte)'Z' ? (byte)(c + 0x20) : c;
    }

    private static int QuestLength(ReadOnlySpan<byte> data)
    {
        var r = new Reader(data.ToArray());
        ReadQuest(r);
        return r.Offset;
    }

    private static int PoolLength(ReadOnlySpan<byte> data)
    {
        var r = new Reader(data.ToArray());
        r.Skip(4 + 64 + 20);
        r.List(4);
        r.List(4);
        r.List(4);
        var n = r.U32();
        for (var j = 0u; j < n; j++)
        {
            r.List(4);
            r.Skip(24);
        }
        return r.Offset;
    }

    private static ReadOnlySpan<byte> CString(ReadOnlySpan<byte> data)
    {
        var end = data.IndexOf((byte)0);
        return end < 0 ? data : data[..end];
    }

    private sealed class Reader(byte[] data)
    {
        public int Offset { get; private set; }
        public int Remaining => data.Length - Offset;

        public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

        public void Skip(long n) => Take(n);

        public byte[] Bytes(long n) => Take(n).ToArray();

        public byte[] From(int start) => data[start..Offset];

        /// <summary>u32 n, then n records of <paramref name="size"/> bytes.</summary>
        public void List(int size) => Take(U32() * (long)size);

        public List<byte[]> Records(uint count, int size)
        {
            if (count * (long)size > Remaining)
            {
                throw new EndOfStreamException();
            }
            var list = new List<byte[]>((int)count);
            for (var i = 0u; i < count; i++)
            {
                list.Add(Bytes(size));
            }
            return list;
        }

        /// <summary>count x {u32 key, u32 n, n x size}, the last of a key kept.</summary>
        public SortedDictionary<uint, byte[]> Map(uint count, int size)
        {
            var map = new SortedDictionary<uint, byte[]>();
            for (var i = 0u; i < count; i++)
            {
                var key = U32();
                var start = Offset;
                List(size);
                map[key] = From(start);
            }
            return map;
        }

        private ReadOnlySpan<byte> Take(long n)
        {
            if (n < 0 || n > Remaining)
            {
                throw new EndOfStreamException();
            }
            var span = data.AsSpan(Offset, (int)n);
            Offset += (int)n;
            return span;
        }
    }

    private sealed class Writer
    {
        private readonly MemoryStream _stream = new();

        public void U32(uint value)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(b, value);
            _stream.Write(b);
        }

        public void Header(params int[] counts)
        {
            foreach (var c in counts)
            {
                U32((uint)c);
            }
        }

        public void Bytes(ReadOnlySpan<byte> data) => _stream.Write(data);

        public void Records(List<byte[]> records)
        {
            foreach (var r in records)
            {
                _stream.Write(r);
            }
        }

        public void Map(SortedDictionary<uint, byte[]> map)
        {
            foreach (var (key, value) in map)
            {
                U32(key);
                _stream.Write(value);
            }
        }

        public byte[] ToArray() => _stream.ToArray();
    }
}
