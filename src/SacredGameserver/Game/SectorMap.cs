using System.Numerics;

namespace SacredGameserver.Game;

/// <summary>
/// What the original keeps per sector in its 40-byte sector table (0x1964 entries, used by 0x4CF0D0): the players
/// that have the sector loaded, whether its scripts ran, and the player that simulates it.
/// </summary>
public sealed class SectorMap
{
    public const int Count = 0x1964;

    private readonly ushort[] _players = new ushort[Count];
    private readonly bool[] _initialized = new bool[Count];
    private readonly byte[] _master = new byte[Count];

    public static bool IsValid(int sector) => sector is > 0 and < Count;

    /// <summary>Bit n-1: player n has the sector loaded.</summary>
    public ushort Players(int sector) => _players[sector];

    public bool IsLoaded(int sector, int slot) => IsValid(sector) && (_players[sector] & Bit(slot)) != 0;

    /// <summary>
    /// The player loaded the sector. FirstVisit: nobody had it loaded ("ENTERSECTOR with scripts"); Initialize:
    /// nobody ever had ("INITSECTOR with scripts").
    /// </summary>
    public (bool FirstVisit, bool Initialize) Enter(int sector, int slot)
    {
        var firstVisit = _players[sector] == 0;
        _players[sector] |= Bit(slot);
        var initialize = firstVisit && !_initialized[sector];
        if (initialize)
        {
            _initialized[sector] = true;
        }
        return (firstVisit, initialize);
    }

    public void Leave(int sector, int slot) => _players[sector] &= (ushort)~Bit(slot);

    /// <summary>The sector's scripts ran (sector table +0x25), as a 0x1B4 upload says.</summary>
    public void MarkInitialized(int sector) => _initialized[sector] = true;

    /// <summary>The player has the sector loaded, as its 0x1B4 upload says; nothing else changes.</summary>
    public void MarkLoaded(int sector, int slot) => _players[sector] |= Bit(slot);

    /// <summary>The player that simulates the sector, 0 for none.</summary>
    public int Master(int sector) => _master[sector];

    public void SetMaster(int sector, int slot) => _master[sector] = (byte)slot;

    /// <summary>The lowest slot other than <paramref name="slot"/> that has the sector loaded, 0 for none.</summary>
    public int OtherPlayer(int sector, int slot)
    {
        var others = _players[sector] & ~Bit(slot);
        return others == 0 ? 0 : BitOperations.TrailingZeroCount(others) + 1;
    }

    /// <summary>The lowest slot that has the sector loaded, 0 for none.</summary>
    public int FirstPlayer(int sector) =>
        _players[sector] == 0 ? 0 : BitOperations.TrailingZeroCount((uint)_players[sector]) + 1;

    /// <summary>A player left: it has no sectors loaded and simulates none.</summary>
    public void Forget(int slot)
    {
        for (var s = 0; s < Count; s++)
        {
            _players[s] &= (ushort)~Bit(slot);
            if (_master[s] == slot)
            {
                _master[s] = 0;
            }
        }
    }

    private static ushort Bit(int slot) => (ushort)(1 << (slot - 1));
}
