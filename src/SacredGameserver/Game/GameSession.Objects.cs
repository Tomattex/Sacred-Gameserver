using System.Buffers.Binary;
using SacredGameserver.Logging;
using SacredGameserver.Protocol.Game;

namespace SacredGameserver.Game;

/// <summary>Object requests the original acts on before, or instead of, passing them on.</summary>
public sealed partial class GameSession
{
    /// <summary>Object flag 0x800: sent to every player whatever its sector (0x4CD040).</summary>
    private const uint SentEverywhere = 0x800;

    /// <summary>Object flag 0x80000000: belongs to its sector, as <see cref="WorldCache.SectorBound"/>.</summary>
    private const uint SectorBoundToo = 0x80000000;

    /// <summary>Creatures carry 19 equipment slots (creature +0x1A4).</summary>
    private const int EquipmentSlots = 0x13;

    /// <summary>
    /// UpdateSector for one object (0x4CD040): the players in the world that don't have it get it with origin 0. A
    /// carried (ethereal) object goes to all of them, placed nowhere unless it is a creature; one in the world to
    /// those with its sector loaded, its owner, and everyone if it isn't bound to its sector.
    /// </summary>
    private void UpdateObject(int reference)
    {
        var owner = _world.OwnerOf(reference);
        if (!_world.Contains(reference) || owner is < 1 or > 16 || _slots[owner] is not { IsReady: true })
        {
            return;
        }
        var (flags, sector) = _world.FlagsAndSector(reference);
        var ethereal = (flags & WorldCache.Ethereal) != 0;
        if (ethereal && !ObjectTypes.IsCreature(_world.TypeOf(reference) ?? 0))
        {
            _world.Move(reference, 0, 0, 0, 0);
        }
        if (_world.CreateMessage(reference) is not { } create)
        {
            return;
        }
        foreach (var p in Players)
        {
            if (p.State != PlayerState.InGame || _world.Knows(reference, p.Slot))
            {
                continue;
            }
            var takes = ethereal || _sectors.IsLoaded(sector, p.Slot) || owner == p.Slot ||
                (flags & SentEverywhere) != 0 || (flags & (WorldCache.SectorBound | SectorBoundToo)) == 0;
            if (!takes || reference <= 16 && _slots[reference] is not { HeroInWorld: true })
            {
                continue;
            }
            Send(p, create.Type, create.Body);
            _world.MarkKnown(reference, p.Slot);
        }
    }

    /// <summary>
    /// 0x11E {u32 creature, u32 slot, u32 item}: a creature equips an item (0x4C54F9). The players in the world that
    /// don't have the item get it first; a missing creature or a slot past the 19th drops the message.
    /// </summary>
    private void OnEquip(Player player, GameMessage message)
    {
        var body = message.Body;
        if (body.Length < 12 || !_world.Contains(BinaryPrimitives.ReadInt32LittleEndian(body)) ||
            BinaryPrimitives.ReadUInt32LittleEndian(body[4..]) >= EquipmentSlots)
        {
            return;
        }
        UpdateObject(BinaryPrimitives.ReadInt32LittleEndian(body[8..]));
        PassOn(player, message);
    }

    /// <summary>0x15E / 0x160 {u32 rider, u32 mount}: a hero's mount goes to the players that lack it first (0x4C6A20).</summary>
    private void OnMount(Player player, GameMessage message)
    {
        var body = message.Body;
        if (body.Length >= 8 && BinaryPrimitives.ReadInt32LittleEndian(body) is >= 1 and <= 16)
        {
            UpdateObject(BinaryPrimitives.ReadInt32LittleEndian(body[4..]));
        }
        PassOn(player, message);
    }

    /// <summary>
    /// 0x140 {u32 item, i32 x, i32 y, u32 layer, u32 sector}: its owner drops an item (0x4C67F2, 0x4CF520); 0x147, a
    /// throw, may move anyone's. The item is back in the world at that place, the players in the world that lack it
    /// get it, and the message goes to those with the sector loaded that have it.
    /// </summary>
    private void OnDrop(Player player, GameMessage message)
    {
        var body = message.Body;
        if (body.Length < 20)
        {
            return;
        }
        var reference = BinaryPrimitives.ReadInt32LittleEndian(body);
        if (!_world.Contains(reference))
        {
            Log.Debug($"{player}: {MessageType.Name(message.Type)} for #{reference}, which doesn't exist, dropped");
            return;
        }
        if (message.Type == 0x140 && _world.OwnerOf(reference) != player.Slot)
        {
            Log.Debug($"{player}: ITEM_DROP of #{reference}, which belongs to #{_world.OwnerOf(reference)}, dropped");
            return;
        }
        _world.ChangeFlags(reference, 0, WorldCache.Ethereal);
        _world.Move(reference,
            BinaryPrimitives.ReadInt32LittleEndian(body[4..]),
            BinaryPrimitives.ReadInt32LittleEndian(body[8..]),
            BinaryPrimitives.ReadUInt32LittleEndian(body[12..]),
            BinaryPrimitives.ReadUInt16LittleEndian(body[16..]));
        UpdateObject(reference);
        PassOn(player, message);
    }

    /// <summary>
    /// 0x172 {u32 ref}: the player asks to simulate an object (0x4C81F0), heroes excepted; everyone that has it
    /// learns the new owner. Not passed on.
    /// </summary>
    private void OnRequestOwner(Player player, ReadOnlySpan<byte> body)
    {
        if (body.Length < 4)
        {
            return;
        }
        var reference = BinaryPrimitives.ReadInt32LittleEndian(body);
        if (reference <= 16 || !_world.Contains(reference))
        {
            Log.Debug($"{player}: OBJECT_REQ_CHANGE_OWNER for #{reference}, no valid object");
            return;
        }
        if (_world.OwnerOf(reference) == player.Slot)
        {
            return;
        }
        _refs.Claim(player.Slot, [reference]);
        SetOwner(reference, player);
    }

    /// <summary>0x18A {u32 ref, u32 type}[]: object types change in the server's copy only (0x4C7333).</summary>
    private void OnObjectTypes(ReadOnlySpan<byte> body)
    {
        for (var i = 0; i + 8 <= body.Length; i += 8)
        {
            _world.SetType(BinaryPrimitives.ReadInt32LittleEndian(body[i..]), BinaryPrimitives.ReadUInt32LittleEndian(body[(i + 4)..]));
        }
    }

    /// <summary>
    /// 0x18C / 0x18D {u32 chest, ...}: a chest opens / closes (0x4C7425, 0x4C7600); one that is already so is left
    /// alone. The opener gets 0x18B with the same body, the players around its hero the message.
    /// </summary>
    private void OnChest(Player player, GameMessage message)
    {
        var body = message.Body;
        var reference = body.Length >= 4 ? BinaryPrimitives.ReadInt32LittleEndian(body) : 0;
        if (!_world.Contains(reference))
        {
            Log.Debug($"{player}: {MessageType.Name(message.Type)} for #{reference}, no valid chest");
            return;
        }
        var open = message.Type == 0x18C;
        if (_world.Flags(reference) is { } flags && ((flags & WorldCache.Open) != 0) == open)
        {
            Log.Debug($"{player}: chest #{reference} is already {(open ? "open" : "closed")}");
            return;
        }
        _world.ChangeFlags(reference, open ? WorldCache.Open : 0, open ? 0 : WorldCache.Open);
        if (open)
        {
            Send(player, 0x18B, body);
        }
        PassOn(player, message);
    }

    /// <summary>
    /// 0x19C / 0x19D {u32 ref, u32 slot}: the object's owner has the server send it to that player (0x4C99C0,
    /// 0x4CDA80), as a _POS update if the player has it, else a _POS create. Not passed on.
    /// </summary>
    private void OnSendObjectTo(Player player, ReadOnlySpan<byte> body)
    {
        if (body.Length < 8)
        {
            return;
        }
        var reference = BinaryPrimitives.ReadInt32LittleEndian(body);
        var slot = BinaryPrimitives.ReadInt32LittleEndian(body[4..]);
        if (!_world.Contains(reference) || _world.OwnerOf(reference) != player.Slot)
        {
            Log.Debug($"{player}: SPECIAL_UPDATE_OBJECT of #{reference}, not its object");
            return;
        }
        if (slot is >= 1 and <= 16 && _slots[slot] is { IsReady: true } to)
        {
            SendObject(to, reference);
        }
    }
}
