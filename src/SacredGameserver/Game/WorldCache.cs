using System.Buffers.Binary;

namespace SacredGameserver.Game;

/// <summary>
/// The objects the players created, as the last create and update message of each. The original keeps real objects
/// and serializes them for players entering a sector (UpdateSector 0x4CD040); replaying the messages gives a player
/// who joins a running session the same objects, with their state as of the last full update.
/// </summary>
public sealed class WorldCache
{
    // Object messages (0x4CE750): +0 u32 ref, +4 u32 object type, then for the _POS variants four dwords of
    // position (sector, x, y, layer) and the object's own data.
    public const ushort Create = 0x16E;
    public const ushort CreatePos = 0x16F;
    public const ushort CreateOther = 0x16D;
    public const ushort Update = 0x16C;
    public const ushort UpdatePos = 0x169;
    public const ushort UpdateOther = 0x16B;
    public const ushort Destroy = 0x166;
    public const ushort DestroyExit = 0x167;

    private readonly Dictionary<int, Entry> _objects = [];

    public int Count => _objects.Count;

    public static bool IsCreate(ushort type) => type is Create or CreatePos or CreateOther;
    public static bool IsUpdate(ushort type) => type is Update or UpdatePos or UpdateOther;
    public static bool IsDestroy(ushort type) => type is Destroy or DestroyExit;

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
            _objects[reference] = new Entry(owner, type, body.ToArray());
        }
        else if (_objects.TryGetValue(reference, out var entry))
        {
            entry.Owner = owner;
            entry.UpdateType = type;
            entry.UpdateBody = body.ToArray();
        }
        return type;
    }

    public void Remove(int reference) => _objects.Remove(reference);

    /// <summary>Gives every object of <paramref name="from"/> (except its hero) to <paramref name="to"/>.</summary>
    public List<int> TransferOwnership(int from, int to)
    {
        var moved = new List<int>();
        foreach (var (reference, entry) in _objects)
        {
            if (entry.Owner == from && reference > 16)
            {
                entry.Owner = to;
                moved.Add(reference);
            }
        }
        return moved;
    }

    /// <summary>The messages that recreate every object: its create, then its latest update.</summary>
    public IEnumerable<(int Owner, ushort Type, byte[] Body)> Snapshot()
    {
        foreach (var e in _objects.Values)
        {
            yield return (e.Owner, e.CreateType, e.CreateBody);
            if (e.UpdateBody is not null)
            {
                yield return (e.Owner, e.UpdateType, e.UpdateBody);
            }
        }
    }

    private sealed class Entry(int owner, ushort createType, byte[] createBody)
    {
        public int Owner { get; set; } = owner;
        public ushort CreateType { get; } = createType;
        public byte[] CreateBody { get; } = createBody;
        public ushort UpdateType { get; set; }
        public byte[]? UpdateBody { get; set; }
    }
}
