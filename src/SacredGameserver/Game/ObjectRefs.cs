namespace SacredGameserver.Game;

/// <summary>
/// Object ids ("refs") are handed out by the server so clients can create objects without clashing
/// (SendNewRefs 0x4D6110). Ids 1..16 are the heroes; the pool is 0x11..0x1FFFB. Each ref remembers its owner slot.
/// The free list is a FIFO: a ref given back goes to the end, so ids of objects that may still exist on some client
/// are reused as late as possible.
/// </summary>
public sealed class ObjectRefs
{
    public const int First = 0x11;
    public const int End = 0x1FFFC;

    private readonly byte[] _owner = new byte[End];
    private readonly Queue<int> _free = new(End - First);

    public ObjectRefs()
    {
        for (var r = First; r < End; r++)
        {
            _free.Enqueue(r);
        }
    }

    public int FreeCount => _free.Count;

    public int OwnerOf(int reference) => reference is >= First and < End ? _owner[reference] : 0;

    /// <summary>Hands out <paramref name="count"/> refs, or returns null if the pool can't cover it.</summary>
    public int[]? Allocate(int slot, int count)
    {
        if (count <= 0 || count >= End)
        {
            return [];
        }
        var refs = new List<int>(count);
        var scanned = 0;
        var limit = _free.Count;
        while (refs.Count < count && scanned++ < limit && _free.TryDequeue(out var r))
        {
            if (_owner[r] != 0)
            {
                // Claimed by force in the meantime; it stays with its owner.
                continue;
            }
            _owner[r] = (byte)slot;
            refs.Add(r);
        }
        if (refs.Count < count)
        {
            foreach (var r in refs)
            {
                _owner[r] = 0;
                _free.Enqueue(r);
            }
            return null;
        }
        return [.. refs];
    }

    /// <summary>A client took refs it already uses (a loaded savegame's objects).</summary>
    public void Claim(int slot, IEnumerable<int> refs)
    {
        foreach (var r in refs)
        {
            if (r is >= First and < End)
            {
                _owner[r] = (byte)slot;
            }
        }
    }

    /// <summary>A destroyed object's ref is free again.</summary>
    public void Free(int reference)
    {
        if (reference is >= First and < End && _owner[reference] != 0)
        {
            _owner[reference] = 0;
            _free.Enqueue(reference);
        }
    }

    /// <summary>Gives back every ref a slot owns; returns how many.</summary>
    public int Release(int slot)
    {
        var count = 0;
        for (var r = First; r < End; r++)
        {
            if (_owner[r] == slot)
            {
                _owner[r] = 0;
                _free.Enqueue(r);
                count++;
            }
        }
        return count;
    }
}
