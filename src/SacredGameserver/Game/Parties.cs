using System.Buffers.Binary;

namespace SacredGameserver.Game;

/// <summary>
/// The players' parties ("teams"), as the original keeps them (singleton 0x475AA0, 0xC4 bytes): per slot its team
/// (1..16, 0 for none) with bit 31 marking the team's leader, and the invitations it sent and received.
/// </summary>
public sealed class Parties
{
    /// <summary>Size of what a player is told: the 16 teams and its two invitation masks (0x13A, 0x00B +0x1B4).</summary>
    public const int InfoSize = 0x48;

    private const uint Leader = 0x80000000;
    private const int MaxMembers = 8;

    private readonly uint[] _team = new uint[17];
    private readonly uint[] _sent = new uint[17];
    private readonly uint[] _received = new uint[17];

    /// <summary>The slot's team, 0 for none (0x475B30).</summary>
    public int TeamOf(int slot) => IsSlot(slot) ? (int)(_team[slot] & ~Leader) : 0;

    /// <summary>How many players are in the team (0x475CB0).</summary>
    public int Members(int team) => team is >= 1 and <= 16 ? Enumerable.Range(1, 16).Count(s => TeamOf(s) == team) : 0;

    /// <summary>
    /// The slot joins a team (0x475CF0): its first member leads it, a full team (8) refuses. Joining doesn't leave
    /// the slot's previous team first.
    /// </summary>
    public bool Join(int slot, int team)
    {
        if (!IsSlot(slot) || team is < 1 or > 16 || Members(team) >= MaxMembers)
        {
            return false;
        }
        _team[slot] = Members(team) == 0 ? (uint)team | Leader : (uint)team;
        return true;
    }

    /// <summary>The slot leaves its team (0x475CF0 with team 0); a leaving leader hands over to the lowest other member.</summary>
    public void Leave(int slot)
    {
        if (!IsSlot(slot))
        {
            return;
        }
        if ((_team[slot] & Leader) != 0)
        {
            var team = TeamOf(slot);
            var heir = Enumerable.Range(1, 16).FirstOrDefault(s => s != slot && TeamOf(s) == team);
            if (heir != 0)
            {
                _team[heir] |= Leader;
            }
        }
        _team[slot] = 0;
    }

    /// <summary><paramref name="from"/> invited <paramref name="to"/> (0x475F30).</summary>
    public void Invite(int to, int from)
    {
        if (IsSlot(to) && IsSlot(from))
        {
            _received[to] |= Bit(from);
            _sent[from] |= Bit(to);
        }
    }

    /// <summary>Every invitation the slot sent or received is gone (0x475F80).</summary>
    public void ClearInvitations(int slot)
    {
        if (!IsSlot(slot))
        {
            return;
        }
        for (var s = 1; s <= 16; s++)
        {
            _sent[s] &= ~Bit(slot);
            _received[s] &= ~Bit(slot);
        }
        _sent[slot] = 0;
        _received[slot] = 0;
    }

    /// <summary>
    /// Whether <paramref name="slot"/> gets what <paramref name="origin"/> sends to its party (broadcast mode 5): the
    /// same team, of two players or more.
    /// </summary>
    public bool SameParty(int origin, int slot)
    {
        var team = TeamOf(origin);
        return team != 0 && Members(team) >= 2 && TeamOf(slot) == team;
    }

    /// <summary>What a player is told about the parties: u32 team[16] (bit 31 the leader), u32 its invitations sent, u32 received.</summary>
    public void Write(Span<byte> info, int slot)
    {
        for (var s = 1; s <= 16; s++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(info[((s - 1) * 4)..], _team[s]);
        }
        BinaryPrimitives.WriteUInt32LittleEndian(info[0x40..], IsSlot(slot) ? _sent[slot] : 0);
        BinaryPrimitives.WriteUInt32LittleEndian(info[0x44..], IsSlot(slot) ? _received[slot] : 0);
    }

    private static bool IsSlot(int slot) => slot is >= 1 and <= 16;

    private static uint Bit(int slot) => 1u << (slot - 1);
}
