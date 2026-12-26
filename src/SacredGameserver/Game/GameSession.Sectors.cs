using System.Buffers.Binary;
using SacredGameserver.Logging;
using SacredGameserver.Protocol.Game;

namespace SacredGameserver.Game;

public sealed partial class GameSession
{
    // 0x148, exactly 62 bytes (0x4CF0D0): u16 current sector, u16 previous sector, u16 entered[9], u16 left[9],
    // u8 firstVisit[9] and u8 initialize[9] (filled in by the server), u32 refs the client has left.
    private const int SectorChangeSize = 0x3E;

    /// <summary>The data flow (0x021) of a slow connection, which gets no creatures with this flag (+0x200).</summary>
    private const byte SlowDataFlow = 1;
    private const uint Dispensable = 0x20;

    private const int SectorsEntered = 0x04;
    private const int SectorsLeft = 0x16;
    private const int SectorsFirstVisit = 0x28;
    private const int SectorsInitialize = 0x31;
    private const int SectorsFreeRefs = 0x3A;
    private const int SectorListLength = 9;

    /// <summary>A client with fewer refs than this left gets <see cref="JoinerRefs"/> more with its 0x148.</summary>
    private const int LowRefs = 500;

    private SectorMap _sectors = new();

    /// <summary>
    /// 0x148: the player's view moved to other sectors (0x4C7202, 0x4CF0D0). The server sends the player the
    /// objects of each sector it entered, echoes the message with the current and previous sector zeroed, the left
    /// list cleared and, per entered sector, whether it was empty and whether its scripts have to run (the client
    /// stays in the loading screen until it has this echo), then sorts out who simulates the sectors. A player in
    /// the world also gets the calendar, and every player the objects it lacks.
    /// </summary>
    private void OnSectorChange(Player player, GameMessage message)
    {
        if (message.Body.Length != SectorChangeSize)
        {
            return;
        }
        var body = message.Body.ToArray();
        if (BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(SectorsFreeRefs)) < LowRefs)
        {
            GrantRefs(player, JoinerRefs);
        }
        var current = BinaryPrimitives.ReadUInt16LittleEndian(body);
        var previous = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(2));
        body.AsSpan(0, 4).Clear();
        for (var i = 0; i < SectorListLength; i++)
        {
            body[SectorsFirstVisit + i] = 0;
            body[SectorsInitialize + i] = 0;
            var entered = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(SectorsEntered + i * 2));
            if (SectorMap.IsValid(entered))
            {
                var (firstVisit, initialize) = _sectors.Enter(entered, player.Slot);
                body[SectorsFirstVisit + i] = firstVisit ? (byte)1 : (byte)0;
                body[SectorsInitialize + i] = initialize ? (byte)1 : (byte)0;
                SendSector(player, entered);
            }
            var left = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(SectorsLeft + i * 2));
            if (SectorMap.IsValid(left))
            {
                _sectors.Leave(left, player.Slot);
                BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(SectorsLeft + i * 2), 0);
            }
        }
        Send(player, MessageType.SectorChange, body);
        Log.Debug($"{player} is in sector {current}, came from {previous}");
        if (SectorMap.IsValid(current))
        {
            player.Sector = current;
        }
        AssignSectorMasters(player, current, previous);
        if (player.State == PlayerState.InGame)
        {
            SendCalendar(player);
        }
        // Whatever came into a loaded sector since, for the players that lack it.
        UpdateAllObjects();
    }

    /// <summary>
    /// The first player in a sector simulates it and is told so with 0x020; a player that simulated the sector it
    /// came from and walks into one someone else simulates gets 0x01F. The sector it came from goes to the lowest
    /// other player that has it loaded, if that player stands in it (0x4CF302..0x4CF4FE).
    /// </summary>
    private void AssignSectorMasters(Player player, int current, int previous)
    {
        var slot = player.Slot;
        if (SectorMap.IsValid(current))
        {
            if (_sectors.Master(current) == 0)
            {
                Send(player, MessageType.SectorMaster, []);
                _sectors.SetMaster(current, slot);
            }
            else if (SectorMap.IsValid(previous) && _sectors.Master(previous) == slot)
            {
                Send(player, MessageType.SectorMasterLost, []);
            }
        }
        if (!SectorMap.IsValid(previous) || _sectors.Master(previous) != slot)
        {
            return;
        }
        _sectors.SetMaster(previous, 0);
        var next = _sectors.OtherPlayer(previous, slot);
        if (next != 0 && _slots[next] is { } heir && heir.Sector == previous)
        {
            Send(heir, MessageType.SectorMaster, []);
            _sectors.SetMaster(previous, next);
        }
    }

    /// <summary>
    /// The objects in a sector for a player that just loaded it (0x4CD4E0). Not the player's own hero nor its mount (its
    /// client would take the rider off and make up another horse), nor the hero of a player whose hero is not in the
    /// world, nor objects whose owner has gone, nor, on a slow connection, creatures marked as dispensable. Another player's creature comes
    /// after its equipment, and goes to the player if its owner's hero is over 3000 from it and the player's under
    /// 1500, unless its owner rides it.
    /// </summary>
    private void SendSector(Player player, int sector)
    {
        foreach (var reference in _world.InSector(sector))
        {
            if (reference == player.Slot || reference == _world.PairedWith(player.Slot) ||
                player.DataFlow == SlowDataFlow && (_world.CreatureFlags(reference) & Dispensable) != 0)
            {
                continue;
            }
            if (_slots[_world.OwnerOf(reference)] is not { IsReady: true } owner)
            {
                continue;
            }
            if (reference <= 16 && !owner.HeroInWorld)
            {
                continue;
            }
            if (owner != player && ObjectTypes.IsCreature(_world.TypeOf(reference) ?? 0))
            {
                var riding = ObjectTypes.IsHorse(_world.TypeOf(reference) ?? 0) ? _world.PairedWith(reference) : 0;
                foreach (var item in _world.EquipmentOf(reference).Where(r => r != 0 && r != reference && _world.Contains(r)))
                {
                    if (item != riding)
                    {
                        _world.Move(item, 0, 0, 0, 0);
                    }
                    SendItem(player, item);
                }
                var (rider, bound) = _world.RiderOf(reference);
                if (rider != owner.Slot && !bound && Distance(reference, owner.Slot) > 3000 && Distance(reference, player.Slot) < 1500)
                {
                    SetOwner(reference, player, 0);
                }
            }
            SendObject(player, reference);
        }
    }
}
