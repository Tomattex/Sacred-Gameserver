using System.Buffers.Binary;
using SacredGameserver.Configuration;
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

    /// <summary>The inventory id of a hero's second inventory (0x11).</summary>
    private const int SecondInventory = 0x11;

    private const ushort SetItem = 0x13F;
    private const ushort DeleteItem = 0x13E;
    private const ushort ItemCorrected = 0x16A;

    /// <summary>What <see cref="Distance"/> gives for objects that are missing or far apart.</summary>
    private const int FarAway = 32000;

    // Doors: 0x111 used while its trigger is set, 0x112 while it isn't. Triggers: 0x1AF TRIGGER_RESETSTATE, 0x1B0
    // TRIGGER_SETSTATE {u32 id, u32 value}.
    private const ushort DoorOpen = 0x111;
    private const ushort DoorClose = 0x112;
    private const ushort TriggerResetState = 0x1AF;
    private const ushort TriggerSetState = 0x1B0;

    // 0x12F {u32 master, u32 creature, u32 active} a hero hires a creature, 0x12E {u32 master, u32 creature} lets it go.
    private const ushort Hired = 0x12F;
    private const ushort Dismissed = 0x12E;

    /// <summary>The last player at each pingpong bat (object +0x68).</summary>
    private readonly Dictionary<int, int> _batters = [];

    /// <summary>Kick reason for destroying an item a hero wears (0x4C4E0A).</summary>
    private const int EquippedDestroyReason = 14;

    /// <summary>A creature's owner silent this long (ms) gives the creature to the hero fighting it.</summary>
    private const int SilentOwner = 10000;

    /// <summary>0x17F lists at most this many creatures (the original's 0x1B8-byte copy).</summary>
    private const int MaxSpotted = 55;

    // Picking up (0x4C6E88): 0x142 tells the players that have the item it is gone, or that it already was; 0x143
    // confirms it to the picker. An item of the quest list of items to collect gets the picker 0x1A2 {u32 ref, u32
    // type} (more of it left) or 0x1A3 (the last one), and those around its hero 0x1A0 {u32 type} or the text 0x19E.
    private const ushort PickUp = 0x141;
    private const ushort ItemTaken = 0x142;
    private const ushort PickedUp = 0x143;
    private const ushort CollectCounted = 0x1A0;
    private const ushort Collected = 0x1A2;
    private const ushort CollectDone = 0x1A3;
    private const uint CollectDoneText = 0x44EB;

    /// <summary>
    /// UpdateSector (0x4CD040): the players in the world that don't have the object get it with origin 0. A carried
    /// (ethereal) object is placed nowhere unless it is a creature, and goes to all of them when it was asked for
    /// alone; one in the world goes to those with its sector loaded; otherwise only to its owner, or everyone if it
    /// has flag 0x800 or isn't bound to its sector. An item in a hero's inventory goes only to that hero's player,
    /// one in the second inventory only to its owner, unless <paramref name="ignoreInventory"/>.
    /// </summary>
    private void UpdateObject(int reference, bool alone = true, bool ignoreInventory = false)
    {
        var owner = _world.OwnerOf(reference);
        if (!IsLiveObject(reference) || owner is < 1 or > 16 || _slots[owner] is not { IsReady: true })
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
        var holder = ignoreInventory ? 0 : _world.HolderOf(reference);
        foreach (var p in Players)
        {
            if (p.State != PlayerState.InGame || _world.Knows(reference, p.Slot))
            {
                continue;
            }
            var takes = (ethereal ? alone : _sectors.IsLoaded(sector, p.Slot)) || owner == p.Slot ||
                (flags & SentEverywhere) != 0 || (flags & (WorldCache.SectorBound | SectorBoundToo)) == 0;
            if (!takes || holder is >= 1 and <= 16 && holder != p.Slot || holder == SecondInventory && owner != p.Slot ||
                reference <= 16 && _slots[reference] is not { HeroInWorld: true })
            {
                continue;
            }
            Send(p, create.Type, create.Body);
            _world.MarkKnown(reference, p.Slot);
        }
    }

    /// <summary>UpdateSector for every object, by ref (0x4CD040 with ref 0).</summary>
    private void UpdateAllObjects()
    {
        foreach (var reference in _world.References())
        {
            UpdateObject(reference, alone: false);
        }
    }

    /// <summary>
    /// 0x11E {u32 creature, u32 slot, u32 item}: a creature equips an item (0x4C54F9). The players in the world that
    /// don't have the item get it first; a missing creature or a slot past the 19th drops the message.
    /// </summary>
    private void OnEquip(Player player, GameMessage message)
    {
        var body = message.Body;
        if (body.Length < 12 || !IsLiveCreature(BinaryPrimitives.ReadInt32LittleEndian(body)) ||
            BinaryPrimitives.ReadUInt32LittleEndian(body[4..]) >= WorldCache.EquipmentSlots)
        {
            return;
        }
        var item = BinaryPrimitives.ReadInt32LittleEndian(body[8..]);
        _world.Equip(BinaryPrimitives.ReadInt32LittleEndian(body), BinaryPrimitives.ReadInt32LittleEndian(body[4..]), item);
        UpdateObject(item, ignoreInventory: true);
        PassOn(player, message);
    }

    /// <summary>0x11D {u32 creature, u32 slot, u32 item}: a creature takes an item off (0x4C55BD); passed on regardless.</summary>
    private void OnUnequip(Player player, GameMessage message)
    {
        var body = message.Body;
        if (body.Length >= 12)
        {
            _world.Unequip(BinaryPrimitives.ReadInt32LittleEndian(body), BinaryPrimitives.ReadInt32LittleEndian(body[4..]),
                BinaryPrimitives.ReadInt32LittleEndian(body[8..]));
        }
        PassOn(player, message);
    }

    /// <summary>
    /// 0x122 {u32 id, inventory}: a player's inventory as a whole (0x4C5D3E), its own main one or the second (0x11).
    /// The items in it are carried, but none becomes held by it.
    /// </summary>
    private void OnInventoryUpload(Player player, ReadOnlySpan<byte> body)
    {
        var id = body.Length < 4 ? 0 : BinaryPrimitives.ReadInt32LittleEndian(body);
        if (id != player.Slot && id != SecondInventory || Inventory.Parse(body[4..]) is not { } inventory)
        {
            Log.Debug($"{player}: inventory #{id} ignored ({body.Length} bytes)");
            return;
        }
        if (id == SecondInventory)
        {
            player.SecondInventory = inventory;
        }
        else
        {
            player.Inventory = inventory;
        }
        foreach (var item in inventory.WeaponSetItems().Concat(inventory.Items()).Where(IsLiveObject))
        {
            _world.ChangeFlags(item, WorldCache.Ethereal, 1);
            _world.Move(item, 0, 0, 0, 0);
        }
    }

    /// <summary>0x45C5E0: 1..16 is that hero's main inventory, 0x11 the second one of the message's player.</summary>
    private Inventory? InventoryOf(int id, int origin) =>
        id == SecondInventory && origin <= 16 ? _slots[origin]?.SecondInventory : id is >= 1 and <= 16 ? _slots[id]?.Inventory : null;

    /// <summary>
    /// 0x13F / 0x13E {u32 item, u32 cell, u32 inventory}: an item is put into / taken out of an inventory (0x4D37F0,
    /// 0x4D3740). Not passed on. An item put in is checked first.
    /// </summary>
    private void OnInventoryItem(Player player, GameMessage message)
    {
        var body = message.Body;
        if (body.Length < 12)
        {
            return;
        }
        var item = BinaryPrimitives.ReadInt32LittleEndian(body);
        var cell = BinaryPrimitives.ReadInt32LittleEndian(body[4..]);
        var id = BinaryPrimitives.ReadInt32LittleEndian(body[8..]);
        var inventory = InventoryOf(id, OriginOf(player, message));
        if (message.Type == SetItem)
        {
            if (inventory is null || !IsLiveObject(item) || !ObjectTypes.IsInventoryItem(_world.TypeOf(item) ?? 0))
            {
                Log.Debug($"{player}: NW_ITEM_SETITEM of #{item} into inventory #{id} ignored");
            }
            else if (!CheckItem(player, item))
            {
                return;
            }
            else if (inventory.Place(cell, item, _world.TypeOf(item)!.Value))
            {
                Carry(item, id);
            }
            else
            {
                Log.Debug($"{player}: #{item} doesn't fit in cell {cell} of inventory #{id}");
            }
            return;
        }
        if (IsLiveObject(item))
        {
            _world.SetHolder(item, 0);
        }
        if (inventory?.Remove(cell) is { } removed and not 0)
        {
            _world.SetHolder(removed, 0);
        }
    }

    /// <summary>
    /// Whether an item may stay (0x4D386E, 0x4C8E66). One whose values are off is corrected and goes out to every
    /// player that has it as 0x16A; one that can't exist is gone from the server, which nobody is told.
    /// </summary>
    private bool CheckItem(Player player, int item)
    {
        var records = _world.ItemRecords(item);
        if (_itemCheck is null || records.IsEmpty)
        {
            return true;
        }
        const int size = ItemData.RecordSize;
        var repair = _options.ItemCheck == ItemCheckMode.Repair;
        Span<byte> copy = records.ToArray();
        var result = _itemCheck.Check(copy[^size..], copy[..^size], repair: false);
        if (result.Cheated)
        {
            Log.Warning($"{player}: item #{item} (type {_world.TypeOf(item)}) can't exist{(repair ? ", refused" : "")}");
            if (repair)
            {
                _world.Remove(item);
            }
            return !repair;
        }
        if (result.Changed)
        {
            Log.Info($"{player}: item #{item} (type {_world.TypeOf(item)}) has values it can't have{(repair ? ", corrected" : "")}");
            _itemCheck.Check(copy[^size..], copy[..^size], repair: true);
        }
        if (repair)
        {
            copy.CopyTo(records);
            if (result.Changed)
            {
                foreach (var p in Players.Where(p => p.IsReady && _world.Knows(item, p.Slot)))
                {
                    Send(p, ItemCorrected, _world.PositionBody(item)!);
                }
            }
        }
        return true;
    }

    /// <summary>An item placed in an inventory (0x4594B0) is held by it, ethereal and nowhere.</summary>
    private void Carry(int item, int holder)
    {
        _world.SetHolder(item, holder);
        _world.ChangeFlags(item, WorldCache.Ethereal, (_world.Flags(item) & SentEverywhere) != 0 ? 1u : 0x40001u);
        _world.Move(item, 0, 0, 0, 0);
    }

    /// <summary>
    /// 0x160 / 0x15E {u32 rider, u32 mount}: a creature mounts or gets off (0x4C6A20). A hero's mount goes to the players
    /// that lack it first.
    /// </summary>
    private void OnMount(Player player, GameMessage message)
    {
        var body = message.Body;
        if (body.Length >= 8)
        {
            var rider = BinaryPrimitives.ReadInt32LittleEndian(body);
            var mount = BinaryPrimitives.ReadInt32LittleEndian(body[4..]);
            if (message.Type == 0x160)
            {
                _world.Mount(rider, mount);
            }
            else
            {
                _world.Dismount(rider, mount);
            }
            if (rider is >= 1 and <= 16)
            {
                UpdateObject(mount);
            }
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
        if (message.Type == 0x140 && (_world.OwnerOf(reference) != player.Slot || _world.HolderOf(reference) != 0))
        {
            Log.Debug($"{player}: ITEM_DROP of #{reference}, which belongs to #{_world.OwnerOf(reference)} or is in an inventory, dropped");
            return;
        }
        PutInWorld(reference, body[4..]);
        UpdateObject(reference);
        PassOn(player, message);
    }

    /// <summary>
    /// 0x13C {u32 item, f32[3], i32 x, i32 y, u32 layer, u32 sector, f32[6] speed and spin, f32[3], u32 creature, ...}:
    /// an item leaves the creature that had it, for instance a dead one's weapon, and falls (0x496070, 0x4184C2). From
    /// then on it is in the world at that place: whoever loads the sector later gets it.
    /// </summary>
    private void OnFly(ReadOnlySpan<byte> body)
    {
        var reference = BinaryPrimitives.ReadInt32LittleEndian(body);
        if (!ObjectTypes.CanFly(_world.TypeOf(reference) ?? 0))
        {
            return;
        }
        _world.TakeOff(reference);
        _world.SetTriggerIndex(reference, 0);
        PutInWorld(reference, body[16..]);
    }

    /// <summary>The object leaves the inventory it is in and lies at {i32 x, i32 y, u32 layer, u32 sector} (0x46B9A0).</summary>
    private void PutInWorld(int reference, ReadOnlySpan<byte> position)
    {
        _world.ChangeFlags(reference, 0, WorldCache.Ethereal);
        if (_world.HolderOf(reference) is >= 1 and <= 16 and var holder)
        {
            _slots[holder]?.Inventory.RemoveItem(reference);
        }
        _world.SetHolder(reference, 0);
        _world.Move(reference,
            BinaryPrimitives.ReadInt32LittleEndian(position),
            BinaryPrimitives.ReadInt32LittleEndian(position[4..]),
            BinaryPrimitives.ReadUInt32LittleEndian(position[8..]),
            BinaryPrimitives.ReadUInt16LittleEndian(position[12..]));
    }

    /// <summary>
    /// 0x141 {u32 item, f32 facing}: the player's hero picks up an item (0x4C6E88). The players around the hero get
    /// the message first, whatever follows. There is no distance or owner check: an item in the world becomes the
    /// picker's and is carried (ethereal); one already carried is refused to everyone that has it.
    /// </summary>
    private void OnPickUp(Player player, GameMessage message)
    {
        PassOn(player, message);
        var body = message.Body;
        if (body.Length < 4 || !_world.Contains(player.Slot))
        {
            return;
        }
        var item = BinaryPrimitives.ReadInt32LittleEndian(body);
        if (!_world.Contains(item))
        {
            Log.Debug($"{player}: PICKUP of #{item}, which doesn't exist");
            return;
        }
        var origin = OriginOf(player, message);
        if ((_world.FlagsAndSector(item).Flags & WorldCache.Ethereal) != 0)
        {
            Log.Debug($"{player}: PICKUP of #{item}, which is already ethereal");
            SendTo(Route.KnowsObject, item, player, toSender: true, ItemTaken, body, origin);
            return;
        }
        _world.ChangeFlags(item, WorldCache.Ethereal, 0);
        SetOwner(item, player, 0);

        var type = _world.TypeOf(item) ?? 0;
        var result = _hunt.Collect(type);
        if (result == HuntResult.NotHunted)
        {
            Send(player, PickedUp, body, origin);
        }
        else
        {
            Log.Info($"{player} collected quest item type {type} ({result})");
            Span<byte> picked = stackalloc byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(picked, item);
            BinaryPrimitives.WriteUInt32LittleEndian(picked[4..], type);
            Send(player, result == HuntResult.Done ? CollectDone : Collected, picked, origin);
            Multicast(HuntLists.SetItems, _hunt.Items, origin, p => p.State == PlayerState.InGame);
            if (result == HuntResult.Done)
            {
                Span<byte> text = stackalloc byte[12];
                BinaryPrimitives.WriteUInt32LittleEndian(text, 0x10);
                BinaryPrimitives.WriteUInt32LittleEndian(text[4..], 3);
                BinaryPrimitives.WriteUInt32LittleEndian(text[8..], CollectDoneText);
                SendTo(Route.SectorLoaded, player.Slot, player, toSender: false, HuntMessage, text, origin);
            }
            else
            {
                SendTo(Route.SectorLoaded, player.Slot, player, toSender: true, CollectCounted, picked[4..], origin);
            }
        }
        SendTo(Route.KnowsObject, item, player, toSender: false, ItemTaken, body, origin);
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
        SetOwner(reference, player, 0);
    }

    /// <summary>
    /// 0x17A {u32 victim, u32, u32, u32 attacker}: damage in a fight (0x4C61DA). A creature fighting a hero goes to
    /// that hero's player (0x4C62B6) if it is 800 or more from its owner's hero and over 100 nearer the fighting one,
    /// or if its owner sent nothing for 10 s. The message goes to the players that have the victim.
    /// </summary>
    private void OnFightDamage(Player player, GameMessage message)
    {
        var body = message.Body;
        if (body.Length >= 16)
        {
            var victim = BinaryPrimitives.ReadInt32LittleEndian(body);
            var attacker = BinaryPrimitives.ReadInt32LittleEndian(body[12..]);
            var (creature, hero) = (attacker, victim) switch
            {
                ( > 16, >= 1 and <= 16) => (attacker, victim),
                ( >= 1 and <= 16, > 16) => (victim, attacker),
                _ => (0, 0),
            };
            if (hero != 0 && IsLiveObject(hero) && IsLiveCreature(creature) && _slots[hero] is { IsReady: true } fighter)
            {
                var owner = _world.OwnerOf(creature);
                var silent = _slots[owner] is { } o ? Ticks - o.LastReceive : 0;
                var fromOwner = Distance(creature, owner);
                if (fromOwner >= 800 && Distance(creature, hero) < fromOwner - 100 || silent > SilentOwner)
                {
                    Log.Debug($"Fight: creature #{creature} goes from #{owner} to {fighter}");
                    SetOwner(creature, fighter, 0);
                }
            }
        }
        PassOn(player, message);
    }

    /// <summary>
    /// 0x17F {u32 creature, u32 flags, {u32 creature, u32 distance}[]}: the creatures a creature of the sender's
    /// sees (0x4CE530); nothing happens unless the first is a creature. One of the list whose owner's hero is gone, or
    /// is over 3000 from it and under 1500 from the sender's (over 1600 and under 800), goes to the sender. Not passed
    /// on, but when the first one's flag 0x8000 changes the others in the world get 0x119 {u32 creature, u32 flags}.
    /// </summary>
    private void OnEnemiesSpotted(Player player, ReadOnlySpan<byte> body)
    {
        if (body.Length < 8 || !IsLiveCreature(BinaryPrimitives.ReadInt32LittleEndian(body)))
        {
            return;
        }
        var spotter = BinaryPrimitives.ReadInt32LittleEndian(body);
        var before = _world.CreatureFlags(spotter);
        _world.SetState(0x17F, body);
        if (_world.CreatureFlags(spotter) is var flags && flags != before)
        {
            Span<byte> state = stackalloc byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(state, spotter);
            BinaryPrimitives.WriteUInt32LittleEndian(state[4..], flags);
            SendTo(Route.InWorld, 0, player, toSender: false, 0x119, state, 0);
        }
        var count = Math.Min((body.Length - 8) / 8, MaxSpotted);
        for (var i = 0; i < count; i++)
        {
            var creature = BinaryPrimitives.ReadInt32LittleEndian(body[(8 + i * 8)..]);
            var seen = BinaryPrimitives.ReadUInt32LittleEndian(body[(12 + i * 8)..]);
            var owner = _world.OwnerOf(creature);
            if (!IsLiveCreature(creature) || owner == player.Slot)
            {
                continue;
            }
            if (!IsLiveObject(owner))
            {
                SetOwner(creature, player, owner);
                continue;
            }
            var fromOwner = Distance(creature, owner);
            if (fromOwner > 3000 && seen < 1500 || fromOwner > 1600 && seen < 800)
            {
                SetOwner(creature, player, 0);
            }
        }
    }

    /// <summary>
    /// 0x166 / 0x167 {u32 ref}: a player destroys an object (0x4C4D86). Destroying an item a hero wears kicks that
    /// hero's player (reason 14) instead. The sender no longer has the object; unless it owns it, that is all. Its
    /// owner destroys a creature's equipment with it. A missing object's ref, if the sender's, is free again.
    /// </summary>
    private void OnDestroy(Player player, GameMessage message)
    {
        if (message.Body.Length < 4)
        {
            return;
        }
        var reference = BinaryPrimitives.ReadInt32LittleEndian(message.Body);
        if (!IsLiveObject(reference))
        {
            if (_refs.OwnerOf(reference) == player.Slot)
            {
                _refs.Free(reference);
            }
            Log.Debug($"{player}: destroy of #{reference}, which doesn't exist");
            return;
        }
        if (!_options.Insecure && _world.EquippedBy(reference) is >= 1 and <= 16 and var hero && _slots[hero] is { IsReady: true } wearer)
        {
            Log.Warning($"Destroy of #{reference}, an equipped item: {wearer} kicked from the game");
            KickWithReason(wearer, EquippedDestroyReason);
            return;
        }
        HandOnMercenaries(reference);
        _world.Unknow(reference, player.Slot);
        if (_world.OwnerOf(reference) != player.Slot)
        {
            return;
        }
        DestroyEquipment(reference);
        Destroy(reference, force166: message.Type == WorldCache.Destroy);
    }

    /// <summary>
    /// 0x12F {u32 master, u32 creature, u32 active}: a hero hires a creature (0x4C5B1A). If another hero had it, that
    /// hero's player gets 0x12E {u32 old master, u32 creature} with origin 0 first. Passed on even when either
    /// isn't a creature, which changes nothing.
    /// </summary>
    private void OnHire(Player player, GameMessage message)
    {
        var body = message.Body;
        if (body.Length >= 12)
        {
            var master = BinaryPrimitives.ReadInt32LittleEndian(body);
            var creature = BinaryPrimitives.ReadInt32LittleEndian(body[4..]);
            if (IsLiveCreature(master) && IsLiveCreature(creature))
            {
                var previous = _world.MasterOf(creature);
                if (previous is >= 1 and <= 16 && previous != master && IsLiveCreature(previous))
                {
                    _world.Dismiss(previous, creature);
                    if (_slots[previous] is { IsReady: true } old)
                    {
                        Span<byte> dismissed = stackalloc byte[8];
                        BinaryPrimitives.WriteInt32LittleEndian(dismissed, previous);
                        BinaryPrimitives.WriteInt32LittleEndian(dismissed[4..], creature);
                        Send(old, Dismissed, dismissed);
                    }
                }
                _world.Hire(master, creature, BinaryPrimitives.ReadUInt32LittleEndian(body[8..]) != 0);
            }
        }
        PassOn(player, message);
    }

    /// <summary>0x12E {u32 master, u32 creature}: the hero lets the creature go (0x4C5C8A); passed on regardless.</summary>
    private void OnDismiss(Player player, GameMessage message)
    {
        var body = message.Body;
        if (body.Length >= 8 && IsLiveCreature(BinaryPrimitives.ReadInt32LittleEndian(body)) &&
            IsLiveCreature(BinaryPrimitives.ReadInt32LittleEndian(body[4..])))
        {
            _world.Dismiss(BinaryPrimitives.ReadInt32LittleEndian(body), BinaryPrimitives.ReadInt32LittleEndian(body[4..]));
        }
        PassOn(player, message);
    }

    /// <summary>
    /// A hero being destroyed or leaving hands its mercenaries on (ProcessMercList 0x4D3AA0): to the first other
    /// member of its party, else the nearest other hero in the world. An active one goes to that hero, told with
    /// 0x12F {u32 hero, u32 creature, u32 1} (origin 0) to the players that have that hero but the old one's; an
    /// inactive one is destroyed; with no hero to take them they stay where they are, masterless.
    /// </summary>
    private void HandOnMercenaries(int hero)
    {
        var mercenaries = _world.MercenariesOf(hero);
        if (hero is < 1 or > 16 || mercenaries.Count is 0 or >= 100)
        {
            return;
        }
        var team = _parties.TeamOf(hero);
        var heir = _parties.Members(team) > 1
            ? Enumerable.Range(1, 16).FirstOrDefault(s => s != hero && _parties.TeamOf(s) == team)
            : Players.Where(p => p.Slot != hero && p.HeroInWorld && IsLiveCreature(p.Slot))
                .OrderBy(p => Distance(hero, p.Slot)).Select(p => p.Slot).FirstOrDefault();
        if (!IsLiveCreature(heir))
        {
            heir = 0;
        }
        Span<byte> hired = stackalloc byte[12];
        foreach (var (creature, active) in mercenaries)
        {
            if (!active)
            {
                Destroy(creature);
            }
            else if (heir != 0)
            {
                _world.Hire(heir, creature, true);
                BinaryPrimitives.WriteInt32LittleEndian(hired, heir);
                BinaryPrimitives.WriteInt32LittleEndian(hired[4..], creature);
                BinaryPrimitives.WriteInt32LittleEndian(hired[8..], 1);
                Multicast(Hired, hired, 0, p => p.Slot != hero && _world.Knows(heir, p.Slot));
                Log.Debug($"Mercenary #{creature} goes from #{hero} to #{heir}");
            }
            _world.Dismiss(hero, creature);
        }
    }

    /// <summary>
    /// A creature's equipment is destroyed with it (0x4C4E3D), slot by slot; the mount slot only for a carried
    /// mount that is no horse, after the mount's own equipment.
    /// </summary>
    private void DestroyEquipment(int creature)
    {
        var equipment = _world.EquipmentOf(creature);
        for (var slot = 0; slot < equipment.Length; slot++)
        {
            var item = equipment[slot];
            if (item == 0 || item == creature)
            {
                continue;
            }
            if (slot != WorldCache.MountSlot)
            {
                Destroy(item);
            }
            else if (IsLiveObject(item) && (_world.FlagsAndSector(item).Flags & WorldCache.Ethereal) != 0 &&
                !ObjectTypes.IsHorse(_world.TypeOf(item) ?? 0))
            {
                foreach (var own in _world.EquipmentOf(item)[..WorldCache.MountSlot])
                {
                    if (own != 0)
                    {
                        Destroy(own);
                    }
                }
                Destroy(item);
            }
        }
    }

    /// <summary>
    /// Destroys an object (0x4CE3B0): 0x166 {u32 ref} for a hero or when asked, else 0x167, with origin 0 to the
    /// players that have it but its owner (nobody for an object without one); then it is gone and its ref free.
    /// </summary>
    private void Destroy(int reference, bool force166 = false)
    {
        if (!IsLiveObject(reference))
        {
            return;
        }
        var owner = _world.OwnerOf(reference);
        var type = force166 || ObjectTypes.IsHero(_world.TypeOf(reference) ?? 0) ? WorldCache.Destroy : WorldCache.DestroyExit;
        if (owner >= 1)
        {
            Multicast(type, BitConverter.GetBytes(reference), 0, p => p.Slot != owner && _world.Knows(reference, p.Slot), toLeaving: true);
        }
        RemoveFromWorldState(reference);
        _world.Remove(reference);
        _refs.Free(reference);
    }

    private void RemoveFromWorldState(int reference)
    {
        if (_world.LatestData(reference) is { } latest && _world.CreatedType(reference) is { } created)
        {
            _worldState.Remove((uint)reference, created, _world.TypeOf(reference) ?? created, latest.Data);
        }
    }

    private bool IsLiveObject(int reference) =>
        _world.Contains(reference) && (_world.FlagsAndSector(reference).Flags & WorldCache.Destroyed) == 0;

    private bool IsLiveCreature(int reference) =>
        IsLiveObject(reference) && ObjectTypes.IsCreature(_world.TypeOf(reference) ?? 0);

    /// <summary>
    /// The distance between two objects as the original measures it (0x433660): the rounded square root of
    /// dx² + dy², or 32000 when the second is missing or they are over 32000 apart on either axis.
    /// </summary>
    private int Distance(int from, int to)
    {
        if (from == to)
        {
            return 0;
        }
        if (_world.Position(from) is not { } a || _world.Position(to) is not { } b)
        {
            return FarAway;
        }
        long dx = b.X - a.X, dy = b.Y - a.Y;
        if (Math.Abs(dx) > FarAway || Math.Abs(dy) > FarAway)
        {
            return FarAway;
        }
        var square = dx * dx + dy * dy;
        var root = (long)Math.Sqrt(square);
        while (root * root > square)
        {
            root--;
        }
        while ((root + 1) * (root + 1) <= square)
        {
            root++;
        }
        return (int)(root < square - root * root ? root + 1 : root);
    }

    /// <summary>
    /// 0x1A4 / 0x1A5 {u32 bat, u32 slot, u32 ball}: in the pingpong minigame a player takes the bat (0x4C95F6). Unless
    /// that player is its owner or its last batter (object +0x68), the bat goes to it, and with 0x1A4 the ball too;
    /// then the players around the sender's hero get the message. A missing bat drops it.
    /// </summary>
    private void OnBatter(Player player, GameMessage message)
    {
        var body = message.Body;
        if (body.Length < 12)
        {
            return;
        }
        var bat = BinaryPrimitives.ReadInt32LittleEndian(body);
        if (!IsLiveObject(bat))
        {
            Log.Debug($"{player}: pingpong batter for #{bat}, no valid object");
            return;
        }
        var slot = BinaryPrimitives.ReadInt32LittleEndian(body[4..]);
        if (slot != 0 && slot != _batters.GetValueOrDefault(bat) && slot != _world.OwnerOf(bat) &&
            slot is >= 1 and <= 16 && _slots[slot] is { IsReady: true } batter)
        {
            SetOwner(bat, batter);
            if (message.Type == 0x1A4)
            {
                SetOwner(BinaryPrimitives.ReadInt32LittleEndian(body[8..]), batter);
            }
        }
        _batters[bat] = slot;
        PassOn(player, message);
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
        var index = _world.TriggerIndexOf(reference);
        _worldState.UseTrigger(index);
        if (open)
        {
            Send(player, 0x18B, body);
        }
        PassOn(player, message);
        SendTriggerState(player, message, index, open ? TriggerSetState : TriggerResetState);
    }

    /// <summary>
    /// 0x111 / 0x112 {u32 door}: a door is used (0x4C7881, 0x4C7758). With its trigger set (0x111) or not (0x112),
    /// the door switches it (event 0x21); the players around the sender's hero get the message, the others in the
    /// world the trigger's state in 0x1AF / 0x1B0. A missing door drops it.
    /// </summary>
    private void OnDoor(Player player, GameMessage message)
    {
        var door = message.Body.Length >= 4 ? BinaryPrimitives.ReadInt32LittleEndian(message.Body) : 0;
        if (!IsLiveObject(door))
        {
            Log.Debug($"{player}: {MessageType.Name(message.Type)} for #{door}, no valid object");
            return;
        }
        var index = _world.TriggerIndexOf(door);
        if (_worldState.Trigger(index) is { } trigger && ((trigger.State & 1) != 0) == (message.Type == DoorOpen))
        {
            _worldState.UseTrigger(index);
        }
        PassOn(player, message);
        SendTriggerState(player, message, index, message.Type == DoorOpen ? TriggerResetState : TriggerSetState);
    }

    /// <summary>
    /// The state of the trigger an object used, {u32 id, u32 state}, to the players in the world without the
    /// sender's hero's sector loaded (mode 4), keeping the message's origin.
    /// </summary>
    private void SendTriggerState(Player player, GameMessage message, int index, ushort type)
    {
        if (_worldState.Trigger(index) is not { } trigger)
        {
            return;
        }
        Span<byte> body = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(body, trigger.Id);
        BinaryPrimitives.WriteUInt32LittleEndian(body[4..], trigger.State);
        SendTo(Route.SectorNotLoaded, player.Slot, player, toSender: false, type, body, OriginOf(player, message));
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
