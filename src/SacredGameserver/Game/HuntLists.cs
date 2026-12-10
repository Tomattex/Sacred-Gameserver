using System.Buffers.Binary;

namespace SacredGameserver.Game;

/// <summary>
/// The quest lists the original keeps for the world (0x5D39FC, 0x5D3A08, ...): creature types to hunt, item types
/// to collect, and a third list. Clients set them whole with 0x1D3, 0x1D4 and 0x1D5 and in their 0x1B1 upload; the
/// server counts kills down in the creature list (0x44E4C0) and serializes all three into the 0x1B1 it answers
/// 0x1B5 with.
/// </summary>
public sealed class HuntLists
{
    public const ushort SetCreatures = 0x1D3;
    public const ushort SetItems = 0x1D4;
    public const ushort SetOther = 0x1D5;

    // Creature and item entries: {u32 type, u32 left, u32 total, char text[64]} (the server reads only the first
    // two); entries of the third list are 12 bytes.
    private const int EntrySize = 76;
    private const int OtherEntrySize = 12;

    /// <summary>Over this many left the count is taken as wrapped and the entry goes (0x44E4C0).</summary>
    private const uint MaxLeft = 200000;

    // 0x1B1 header dwords 7..9 count the entries of the three lists, which end the message (0x4D2735, 0x4D2A32).
    private const int WorldStateCounts = 28;

    private static readonly int[] EntrySizes = [EntrySize, EntrySize, OtherEntrySize];

    private readonly byte[][] _lists = [[], [], []];

    public ReadOnlySpan<byte> Creatures => _lists[0];

    /// <summary>A client's 0x1D3, 0x1D4 or 0x1D5 replaces that list (0x4C7FD0); a partial entry is dropped.</summary>
    public void Set(ushort type, ReadOnlySpan<byte> body)
    {
        var list = type - SetCreatures;
        _lists[list] = body[..(body.Length / EntrySizes[list] * EntrySizes[list])].ToArray();
    }

    /// <summary>A 0x1B1 upload sets each list its header counts entries for; a count of 0 keeps it (0x4D1240).</summary>
    public void ReadWorldState(ReadOnlySpan<byte> body)
    {
        if (TailSize(body) is not { } tail)
        {
            return;
        }
        var offset = body.Length - tail;
        for (var i = 0; i < _lists.Length; i++)
        {
            var size = Count(body, i) * EntrySizes[i];
            if (size > 0)
            {
                _lists[i] = body.Slice(offset, size).ToArray();
            }
            offset += size;
        }
    }

    /// <summary>The 0x1B1 <paramref name="body"/> with its lists replaced by the current ones.</summary>
    public byte[] WriteWorldState(ReadOnlySpan<byte> body)
    {
        if (TailSize(body) is not { } tail)
        {
            return body.ToArray();
        }
        var head = body[..^tail];
        var result = new byte[head.Length + _lists.Sum(l => l.Length)];
        head.CopyTo(result);
        var offset = head.Length;
        for (var i = 0; i < _lists.Length; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(WorldStateCounts + i * 4), _lists[i].Length / EntrySizes[i]);
            _lists[i].CopyTo(result, offset);
            offset += _lists[i].Length;
        }
        return result;
    }

    public ReadOnlySpan<byte> Items => _lists[1];

    /// <summary>A creature of <paramref name="type"/> was killed: it counts down in the creature list (0x44E4C0).</summary>
    public HuntResult Kill(uint type) => CountDown(0, type);

    /// <summary>
    /// An item of <paramref name="type"/> was picked up: it counts down in the item list (0x44E5B0). Before that,
    /// every item entry of a creature type (classes 2, 3 and 0x20; only 3 has types) takes the type the first
    /// matching entry of the third list {u32 from, u32 to, u32} maps it to, for good.
    /// </summary>
    public HuntResult Collect(uint type)
    {
        var items = _lists[1];
        var other = _lists[2];
        for (var offset = 0; offset < items.Length; offset += EntrySize)
        {
            var entry = BinaryPrimitives.ReadUInt32LittleEndian(items.AsSpan(offset));
            if (!ObjectTypes.IsCreature(entry))
            {
                continue;
            }
            for (var map = 0; map < other.Length; map += OtherEntrySize)
            {
                if (BinaryPrimitives.ReadUInt32LittleEndian(other.AsSpan(map)) == entry)
                {
                    other.AsSpan(map + 4, 4).CopyTo(items.AsSpan(offset));
                    break;
                }
            }
        }
        return CountDown(1, type);
    }

    /// <summary>The type's entry counts down, and goes when none are left, the last entry taking its place.</summary>
    private HuntResult CountDown(int index, uint type)
    {
        var list = _lists[index];
        for (var offset = 0; offset < list.Length; offset += EntrySize)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(list.AsSpan(offset)) != type)
            {
                continue;
            }
            var left = BinaryPrimitives.ReadUInt32LittleEndian(list.AsSpan(offset + 4)) - 1;
            BinaryPrimitives.WriteUInt32LittleEndian(list.AsSpan(offset + 4), left);
            if (left != 0 && left <= MaxLeft)
            {
                return HuntResult.Counted;
            }
            list.AsSpan(list.Length - EntrySize).CopyTo(list.AsSpan(offset));
            _lists[index] = list[..^EntrySize];
            return HuntResult.Done;
        }
        return HuntResult.NotHunted;
    }

    private static int Count(ReadOnlySpan<byte> body, int list) =>
        BinaryPrimitives.ReadInt32LittleEndian(body[(WorldStateCounts + list * 4)..]);

    /// <summary>The size of the lists at the end of a 0x1B1, null if the message is too short for them.</summary>
    private static int? TailSize(ReadOnlySpan<byte> body)
    {
        if (body.Length < WorldStateCounts + 12)
        {
            return null;
        }
        long tail = 0;
        for (var i = 0; i < EntrySizes.Length; i++)
        {
            var count = Count(body, i);
            if (count < 0)
            {
                return null;
            }
            tail += (long)count * EntrySizes[i];
        }
        return tail <= body.Length - WorldStateCounts - 12 ? (int)tail : null;
    }
}

public enum HuntResult
{
    NotHunted,

    /// <summary>Counted; more of the type are left.</summary>
    Counted,

    /// <summary>The last one of the type: its entry is gone.</summary>
    Done,
}
