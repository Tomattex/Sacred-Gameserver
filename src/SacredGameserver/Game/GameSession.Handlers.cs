using System.Buffers.Binary;
using System.Text;
using SacredGameserver.Logging;
using SacredGameserver.Protocol.Game;
using SacredGameserver.Protocol.Lobby;

namespace SacredGameserver.Game;

public sealed partial class GameSession
{
    // Game messages handled natively; see Dispatch for the rest.
    private const ushort StartedGame = 0x015;
    private const ushort StartedGameHost = 0x016;
    private const ushort EnteredWorld = 0x017;
    private const ushort EnteredWorldHost = 0x018;

    // Object messages that change part of an object that exists (0x4CE750): FX_UPDATE, UPDATE_STATDATA, and one
    // the original only applies to its copy (0x46D5C0).
    private const ushort FxUpdate = 0x11A;
    private const ushort StatDataUpdate = 0x11B;
    private const ushort ObjectChange = 0x14B;

    /// <summary>Refs every other player gets when the host enters the world (0x4CA0D3).</summary>
    private const int JoinerRefs = 1000;

    private const int ChatBodySize = 0x104;

    private const ushort InventoryUpload = 0x122;
    private const ushort InventoryFlags = 0x123;
    private const ushort FreeRefs = 0x197;

    /// <summary>
    /// Types gameserver.exe has a handler for (its dispatch table at 0x4CC6E0). Those not implemented here are
    /// relayed to the other players, which is what most of those handlers end with; the original ignores every
    /// other type, and so does this server.
    /// </summary>
    private static readonly HashSet<ushort> VanillaHandled =
    [
        0x003, 0x004, 0x005, 0x006, 0x007, 0x009, 0x00A, 0x00F, 0x012, 0x015, 0x016, 0x017, 0x018, 0x019, 0x01A,
        0x01B, 0x01C, 0x01D, 0x01E, 0x021, 0x022, 0x023, 0x024, 0x025, 0x029, 0x031, 0x032, 0x034, 0x035, 0x036,
        0x037, 0x038, 0x039, 0x03A, 0x03B, 0x03C, 0x03D, 0x03E, 0x040, 0x041, 0x042, 0x043, 0x044, 0x045,
        0x101, 0x102, 0x103, 0x104, 0x105, 0x106, 0x107, 0x109, 0x10A, 0x10B, 0x10C, 0x10D, 0x10E, 0x10F, 0x111,
        0x112, 0x113, 0x114, 0x118, 0x119, 0x11A, 0x11B, 0x11C, 0x11D, 0x11E, 0x11F, 0x120, 0x121, 0x122, 0x123,
        0x125, 0x126, 0x127, 0x128, 0x129, 0x12A, 0x12B, 0x12C, 0x12D, 0x12E, 0x12F, 0x130, 0x131, 0x134, 0x135,
        0x138, 0x139, 0x13B, 0x13C, 0x13E, 0x13F, 0x140, 0x141, 0x144, 0x145, 0x146, 0x147, 0x148, 0x149, 0x14A,
        0x14B, 0x14C, 0x14D, 0x14E, 0x14F, 0x150, 0x151, 0x152, 0x153, 0x154, 0x155, 0x156, 0x157, 0x15A, 0x15B,
        0x15C, 0x15D, 0x15E, 0x160, 0x161, 0x162, 0x163, 0x164, 0x165, 0x166, 0x167, 0x168, 0x169, 0x16B, 0x16C,
        0x16D, 0x16E, 0x16F, 0x170, 0x172, 0x173, 0x174, 0x175, 0x176, 0x177, 0x178, 0x179, 0x17A, 0x17B, 0x17C,
        0x17D, 0x17F, 0x180, 0x181, 0x182, 0x183, 0x184, 0x185, 0x186, 0x187, 0x188, 0x189, 0x18A, 0x18C, 0x18D,
        0x18E, 0x18F, 0x190, 0x191, 0x192, 0x193, 0x194, 0x195, 0x196, 0x197, 0x198, 0x199, 0x19B, 0x19C, 0x19D,
        0x1A4, 0x1A5, 0x1A6, 0x1A9, 0x1AE, 0x1AF, 0x1B0, 0x1B1, 0x1B2, 0x1B3, 0x1B4, 0x1B5, 0x1B6, 0x1B7, 0x1B8,
        0x1B9, 0x1BA, 0x1BB, 0x1BC, 0x1BD, 0x1BE, 0x1BF, 0x1C0, 0x1C1, 0x1C2, 0x1C3, 0x1C4, 0x1C5, 0x1C6, 0x1C7,
        0x1C8, 0x1C9, 0x1CB, 0x1CC, 0x1CD, 0x1CE, 0x1CF, 0x1D0, 0x1D1, 0x1D2, 0x1D3, 0x1D4, 0x1D5,
    ];

    /// <summary>
    /// Types the original drops on purpose (0x00B, 0x046, ...), and types its own threads queue for the main loop
    /// (lobby events 0x024..0x03E, connection events 0x101..0x10B): a client sending one of those gets nowhere.
    /// </summary>
    private static readonly HashSet<ushort> VanillaIgnored =
    [
        0x00B, 0x046, 0x048, 0x108, 0x19A, 0x1A7, 0x1A8,
        0x024, 0x025, 0x031, 0x034, 0x037, 0x038, 0x039, 0x03A, 0x03B, 0x03C, 0x03D, 0x03E,
        0x101, 0x102, 0x103, 0x104, 0x105, 0x106, 0x107, 0x109, 0x10A, 0x10B,
    ];

    private void Dispatch(Player player, GameMessage message)
    {
        var body = message.Body;
        player.Character?.Observe(message.Type, body, _world.TypeOf);
        switch (message.Type)
        {
            case MessageType.ChatPublic:
            case MessageType.ChatTeam:
                OnChat(player, message.Type, body);
                return;
            case MessageType.ChatPrivate:
                OnPrivateChat(player, body);
                return;
            case MessageType.Password:
                OnPassword(player, message);
                return;
            case EnteredWorld:
            case EnteredWorldHost:
                OnEnteredWorld(player, message);
                return;
            case StartedGame:
            case StartedGameHost:
                OnStartedGame(player, message);
                return;
            case MessageType.TimeSync when body.Length >= 8:
                OnTimeSync(player, body);
                return;
            case MessageType.TimeSyncReply when body.Length >= 8:
                player.RoundTrip = (int)(Now - BinaryPrimitives.ReadUInt32LittleEndian(body[4..]));
                return;
            case MessageType.LobbyForwardA or MessageType.LobbyForwardB when body.Length >= 4:
                ForwardByLobbyId(player, message);
                return;
            case MessageType.RequestRefs when body.Length >= 4:
                GrantRefs(player, BinaryPrimitives.ReadInt32LittleEndian(body));
                return;
            case MessageType.RequestTriggers when body.Length >= 8:
                OnRequestTriggers(player, body);
                return;
            case MessageType.ClaimRefs:
                OnClaimRefs(player, body);
                return;
            case MessageType.Kick or MessageType.KickQuietly when body.Length >= 8:
                OnKickRequest(player, message.Type, body);
                return;
            case MessageType.SectorChange:
                OnSectorChange(player, message);
                return;
            case MessageType.HeroInWorld:
                OnHeroInWorld(player);
                return;
            case MessageType.PlayerLeft or MessageType.LeaveAndClose:
                OnLeaveRequest(player, message);
                return;
            case MessageType.ObjectUnloaded when body.Length >= 4:
                OnObjectUnloaded(player, BinaryPrimitives.ReadInt32LittleEndian(body));
                return;
            case 0x1B1 or 0x1B2 or 0x1B3 or 0x1B4:
                OnWorldState(player, message.Type, body);
                return;
            case MessageType.WorldStateRequest:
                OnWorldStateRequest(player);
                return;
            case MessageType.Kill when body.Length >= 12:
                OnKill(player, message);
                return;
            case ChangeType when body.Length >= 8:
                _world.SetType(BinaryPrimitives.ReadInt32LittleEndian(body), BinaryPrimitives.ReadUInt32LittleEndian(body[4..]));
                break;
            case HuntLists.SetCreatures or HuntLists.SetItems or HuntLists.SetOther:
                _hunt.Set(message.Type, body);
                break;
            case 0x15D or >= 0x185 and <= 0x188 or 0x18F or >= 0x1AE and <= 0x1B0 or 0x1B7 or 0x1B8 or >= 0x1BA and <= 0x1C2 or
                >= 0x1C5 and <= 0x1C9 or 0x1CB or 0x1CE or 0x1CF or 0x1D0 or 0x1D1:
                // The world state changes, then the message is routed (to the players in the world, 0x18F to its slot).
                _worldState.Apply(message.Type, body);
                break;
            case 0x1B9 when body.Length >= 4 && IsLiveObject(BinaryPrimitives.ReadInt32LittleEndian(body)):
                _worldState.Apply(message.Type, body);
                break;
            case InventoryUpload:
                OnInventoryUpload(player, body);
                return;
            case InventoryFlags or FreeRefs:
                // The original keeps an inventory's flags to itself (0x4C5DF0) and only checks the free ref list
                // (0x4C82C9); neither goes to the other players.
                return;
            case 0x006 or 0x007 when body.Length >= 4:
                OnIgnoreChat(player, message.Type, body);
                return;
            case MessageType.Error when body.Length >= 4:
                OnClientError(player, message);
                return;
            case 0x00A when body.Length >= 4:
                SendError(player, BinaryPrimitives.ReadUInt32LittleEndian(body));
                return;
            case 0x019 or 0x01A:
                OnLock(player, message);
                return;
            case MessageType.PlayerList:
                OnPlayerRecord(player, body);
                return;
            case 0x01D:
                OnSavegameFlag(player);
                return;
            case 0x01E or 0x022 or 0x023:
                // Game flags, session name, player limit: a preconfigured session takes none of them (0x4CAC9F).
                SendError(player, NotAllowedError);
                return;
            case 0x021 when body.Length >= 4:
                OnDataFlow(player, body);
                return;
            case MessageType.InternalStartTimeSync:
                StartTimeSync(player);
                return;
            case 0x134 or 0x135:
                OnPause(player, message);
                return;
            case 0x152:
                // ReleaseClientRefs (0x4CE2D0): the player's refs are free again and it has no objects.
                _refs.Release(player.Slot);
                _world.Forget(player.Slot);
                return;
            case 0x15A:
                // SESSION_SAVE_STARTPOS: the host of a campaign or underworld session stores where the savegame
                // starts (0x4C4BD1); this server writes no savegame.
                if (!player.IsHost || (_options.Flags & (ServerFlags.Campaign | ServerFlags.Underworld)) == 0)
                {
                    SendError(player, NotAllowedError);
                }
                return;
            case 0x15B when body.Length >= 1:
                OnHostHandover(player, body);
                return;
            case 0x11C when IsLiveObject(body.Length < 4 ? 0 : BinaryPrimitives.ReadInt32LittleEndian(body)):
                _world.Change(message.Type, body);
                break;
            case 0x11E:
                OnEquip(player, message);
                return;
            case 0x15E or 0x160:
                OnMount(player, message);
                return;
            case 0x113 or 0x119 or 0x120 or 0x121 or 0x173 or 0x175 or 0x176 or 0x178:
                _world.SetState(message.Type, body);
                break;
            case 0x140 or 0x147:
                OnDrop(player, message);
                return;
            case 0x13C when body.Length >= 32 && IsLiveObject(BinaryPrimitives.ReadInt32LittleEndian(body)):
                OnFly(message.Body);
                break;
            case PickUp:
                OnPickUp(player, message);
                return;
            case TradeMessage:
                OnTrade(player, body);
                return;
            case 0x127 when body.Length >= 8 && IsLiveObject(BinaryPrimitives.ReadInt32LittleEndian(body)):
                _world.AddExperience(BinaryPrimitives.ReadInt32LittleEndian(body), BinaryPrimitives.ReadUInt32LittleEndian(body[4..]));
                break;
            case 0x128 when body.Length >= 8 && IsLiveObject(BinaryPrimitives.ReadInt32LittleEndian(body)):
                _world.SetHealth(BinaryPrimitives.ReadInt32LittleEndian(body), BinaryPrimitives.ReadUInt32LittleEndian(body[4..]));
                break;
            case 0x17A:
                OnFightDamage(player, message);
                return;
            case WorldCache.Destroy or WorldCache.DestroyExit:
                OnDestroy(player, message);
                return;
            case SetItem or DeleteItem:
                OnInventoryItem(player, message);
                return;
            case 0x11D:
                OnUnequip(player, message);
                return;
            case Hired:
                OnHire(player, message);
                return;
            case 0x1A4 or 0x1A5:
                OnBatter(player, message);
                return;
            case Dismissed:
                OnDismiss(player, message);
                return;
            case 0x17F:
                OnEnemiesSpotted(player, body);
                return;
            case 0x172:
                OnRequestOwner(player, body);
                return;
            case 0x18A:
                OnObjectTypes(body);
                return;
            case 0x18C or 0x18D:
                OnChest(player, message);
                return;
            case DoorOpen or DoorClose:
                OnDoor(player, message);
                return;
            case 0x174 when body.Length >= 8:
                // OBJECT_SET_TRIGGER {u32 ref, u32 index} (0x4C5336): the object's trigger table entry.
                _world.SetTriggerIndex(BinaryPrimitives.ReadInt32LittleEndian(body), BinaryPrimitives.ReadInt32LittleEndian(body[4..]));
                break;
            case 0x19C or 0x19D:
                OnSendObjectTo(player, body);
                return;
            case JoinParty:
                OnJoinParty(player, message);
                return;
            case InviteToParty:
                OnInviteToParty(player, message);
                return;
            case LeaveParty:
                OnLeaveParty(player, message);
                return;
        }

        if (VanillaIgnored.Contains(message.Type))
        {
            return;
        }
        if (WorldCache.IsCreate(message.Type) || WorldCache.IsUpdate(message.Type) ||
            message.Type is FxUpdate or StatDataUpdate or ObjectChange)
        {
            OnObject(player, message);
            return;
        }
        if (VanillaHandled.Contains(message.Type))
        {
            // Most other handlers end by passing the message on.
            player.LastActivity = Ticks;
            player.IdleWarned = false;
            PassOn(player, message);
            if (message.Type == 0x183)
            {
                // The others get it first (0x4C6996): it may move the creature.
                _world.SetState(message.Type, body);
            }
            return;
        }
        Log.Debug($"{player}: unhandled {MessageType.Name(message.Type)} dropped");
    }

    /// <summary>
    /// The origin a relayed message keeps: the original passes the client's origin field on (a host speaks for
    /// the creatures it simulates); a message without one is the sender's.
    /// </summary>
    private static int OriginOf(Player sender, GameMessage message) =>
        message.Origin is >= 1 and <= GameMessage.ServerOrigin ? message.Origin : sender.Slot;

    /// <summary>Re-sends a player's message to the other players.</summary>
    private void Relay(Player from, GameMessage message) =>
        Broadcast(message.Type, message.Body, OriginOf(from, message), p => p != from);

    /// <summary>
    /// Object messages (0x4C4D07). A create goes to the players in the world that don't have the object yet (the
    /// original serializes it for them, UpdateSector 0x4CD040); 0x16C, 0x169, 0x11A and 0x11B go to the players that
    /// have it (broadcast mode 6); 0x16D, 0x16B and 0x14B only change the server's copy.
    /// </summary>
    private void OnObject(Player player, GameMessage message)
    {
        var body = message.Body;
        if (body.Length < 4)
        {
            return;
        }
        if (!CheckHeroType(message.Type, body))
        {
            return;
        }
        if (message.Type == WorldCache.UpdateOther && body.Length <= 24)
        {
            // A Closed Net client quitting through its menu sends its hero as 0x16B, without the object data (a
            // client bug): the time to save it.
            Log.Debug($"{player}: 0x16B without object data for #{BinaryPrimitives.ReadInt32LittleEndian(body)}");
            if (BinaryPrimitives.ReadInt32LittleEndian(body) == player.Slot)
            {
                SaveCharacter(player);
            }
            return;
        }
        var origin = OriginOf(player, message);
        var reference = BinaryPrimitives.ReadInt32LittleEndian(body);
        var live = IsLiveObject(reference);
        if (WorldCache.IsCreate(message.Type) && live)
        {
            if (body.Length >= 8 && _world.TypeOf(reference) == BinaryPrimitives.ReadUInt32LittleEndian(body[4..]))
            {
                Log.Debug($"{player}: create of #{reference}, which exists already, dropped");
                return;
            }
            // A create over a live object of another type takes the old one out of the server's copy first (0x46ADD0).
            RemoveFromWorldState(reference);
        }
        if (WorldCache.IsUpdate(message.Type) && live && !MayUpdate(player, message, reference))
        {
            Log.Debug($"{player}: invalid update of #{reference}, owned by #{_world.OwnerOf(reference)}");
            Send(player, WorldCache.DestroyExit, body[..4]);
            _world.Unknow(reference, player.Slot);
            if (message.Type == WorldCache.Update)
            {
                SendItem(player, reference);
            }
            else
            {
                SendObject(player, reference);
            }
            return;
        }
        if (message.Type is FxUpdate or StatDataUpdate or ObjectChange)
        {
            _world.Change(message.Type, body);
            if (live && message.Type != ObjectChange)
            {
                Broadcast(message.Type, body, origin, p => p != player && _world.Knows(reference, p.Slot));
            }
            return;
        }
        var type = _world.Record(player.Slot, message.Type, body);
        switch (type)
        {
            case WorldCache.Create or WorldCache.CreatePos:
                _worldState.RegisterCreate(type, body);
                UpdateObject(reference);
                break;
            case WorldCache.Update or WorldCache.UpdatePos:
                Broadcast(type, body, origin, p => p != player && _world.Knows(reference, p.Slot));
                break;
        }
    }

    /// <summary>
    /// Only an object's owner may update it (0x4CE91D); a creature other than a hero, anyone.
    /// Another sender is told the object is gone and gets the server's copy of it.
    /// </summary>
    private bool MayUpdate(Player player, GameMessage message, int reference) =>
        _world.OwnerOf(reference) == player.Slot ||
        reference > 16 && _world.HolderOf(reference) == 0 && ObjectTypes.IsCreature(_world.TypeOf(reference) ?? 0) &&
        ObjectTypes.IsCreature(WorldCache.DataType(message.Type, message.Body) ?? 0);

    /// <summary>
    /// TransferObjects (0x4CDE70), for a player in the world leaving while the host is in the world: its hero's
    /// equipment goes, its mercenaries to another hero, then the hero (0x166); of its other objects, by ref, those in its inventories and those bound to a
    /// sector nobody else has loaded are destroyed (a creature's equipment first), the others go to the host (0x171,
    /// not told to the leaver). Then every player in the world gets the objects it lacks.
    /// </summary>
    private void TransferObjects(Player leaving)
    {
        var heir = Players.FirstOrDefault(p => p.IsHost && p != leaving && p.State == PlayerState.InGame);
        if (heir is null)
        {
            return;
        }
        var destroyed = 0;
        var moved = 0;
        if (IsLiveObject(leaving.Slot))
        {
            foreach (var item in _world.EquipmentOf(leaving.Slot).Where(r => r != 0 && r != leaving.Slot))
            {
                Destroy(item);
                destroyed++;
            }
            HandOnMercenaries(leaving.Slot);
            Destroy(leaving.Slot);
            destroyed++;
        }
        foreach (var reference in _world.OwnedBy(leaving.Slot))
        {
            if (!IsLiveObject(reference) || _world.OwnerOf(reference) != leaving.Slot)
            {
                continue;
            }
            var holder = _world.HolderOf(reference);
            var (flags, sector) = _world.FlagsAndSector(reference);
            if (holder == leaving.Slot || holder == SecondInventory)
            {
                Destroy(reference);
                destroyed++;
            }
            else if ((flags & (WorldCache.Ethereal | 1)) == 0 && SectorMap.IsValid(sector) &&
                (flags & (WorldCache.SectorBound | SectorBoundToo)) != 0 &&
                (_sectors.Players(sector) & ~(1 << (leaving.Slot - 1))) == 0)
            {
                foreach (var item in _world.EquipmentOf(reference).Where(r => r != 0 && r != reference))
                {
                    Destroy(item);
                }
                Destroy(reference);
                destroyed++;
            }
            else
            {
                SetOwner(reference, heir, leaving.Slot);
                moved++;
            }
        }
        if (destroyed + moved > 0)
        {
            Log.Info($"TransferObjects: deleted {destroyed} and transferred {moved} objects from #{leaving.Slot} to {heir}");
        }
        UpdateAllObjects();
    }

    /// <summary>
    /// 0x00F, empty: the player's hero is in the world (0x4CA1E1). The player list shows it (record +6), and the
    /// other players whose hero is in the world get the hero.
    /// </summary>
    private void OnHeroInWorld(Player player)
    {
        player.HeroInWorld = true;
        SendPlayerList();
        foreach (var p in Players.Where(p => p != player && p.IsReady && p.HeroInWorld))
        {
            SendObject(p, player.Slot);
        }
    }

    /// <summary>
    /// 0x150 / 0x01C {u32 reason}: the player leaves the game (0x4CA4F9). A client that sends 0x150 waits for its own
    /// 0x150 back (and gets the player list after it if that changed), then closes the connection itself; 0x01C is
    /// closed by the server, and the others are told without the leaver.
    /// </summary>
    private void OnLeaveRequest(Player player, GameMessage message)
    {
        var reason = message.Body.Length >= 4 ? BinaryPrimitives.ReadInt32LittleEndian(message.Body) : 0;
        Log.Info($"{player} leaves the game (reason {reason})");
        if (reason == CheatReason)
        {
            OnCheatReported(player);
        }
        if (message.Type == MessageType.LeaveAndClose)
        {
            Leave(player, reason, requested: false);
            RemovePlayer(player, "left the game", notifyConnection: true);
            return;
        }
        Leave(player, reason, requested: true);
        SendPlayerList(leaver: player);
        Changed?.Invoke();
    }

    /// <summary>
    /// 0x168 {u32 ref}: the player dropped the object, e.g. a monster of a sector it unloaded (0x4C4FE6). If it was
    /// the owner: a carried (ethereal) object is destroyed; any other goes to the lowest player with the object's
    /// sector loaded (an object bound to its sector; that may be the sender again) or the first other player in the
    /// world, with 0x171 to the players that have it but the sender; with nobody to take it, it is destroyed with its
    /// equipment, and a player entering the sector later doesn't get it.
    /// </summary>
    private void OnObjectUnloaded(Player player, int reference)
    {
        if (!_world.Contains(reference))
        {
            return;
        }
        _world.Unknow(reference, player.Slot);
        if (_world.OwnerOf(reference) != player.Slot)
        {
            return;
        }
        var (flags, sector) = _world.FlagsAndSector(reference);
        if ((flags & WorldCache.Ethereal) != 0)
        {
            Destroy(reference);
            return;
        }
        var heir = (flags & WorldCache.SectorBound) != 0
            ? SectorMap.IsValid(sector) ? _slots[_sectors.FirstPlayer(sector)] : null
            : Players.FirstOrDefault(p => p != player && p.State == PlayerState.InGame);
        if (heir is not null)
        {
            _world.SetOwner(reference, 0);
            SetOwner(reference, heir, player.Slot);
            return;
        }
        DestroyEquipment(reference);
        Destroy(reference);
    }

    /// <summary>
    /// setObjectOwner (0x4D6950): the player simulates the object now, and the ref is its. Unless it already owned
    /// the object, a creature's equipment goes along first (not a horse it rides), and the players that have the
    /// object, but <paramref name="previous"/>, get 0x171 {u32 ref, u32 owner} with origin 0.
    /// </summary>
    private void SetOwner(int reference, Player owner, int previous = 0)
    {
        if (!_world.Contains(reference))
        {
            return;
        }
        _refs.Claim(owner.Slot, [reference]);
        if (_world.OwnerOf(reference) == owner.Slot)
        {
            return;
        }
        _world.SetOwner(reference, owner.Slot);
        var equipment = _world.EquipmentOf(reference);
        for (var slot = 0; slot < equipment.Length; slot++)
        {
            var item = equipment[slot];
            if (item != 0 && !(slot == WorldCache.MountSlot && ObjectTypes.IsHorse(_world.TypeOf(item) ?? 0)))
            {
                SetOwner(item, owner, previous);
            }
        }
        Span<byte> body = stackalloc byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(body, reference);
        BinaryPrimitives.WriteInt32LittleEndian(body[4..], owner.Slot);
        Multicast(MessageType.ObjectOwner, body, 0, p => p.Slot != previous && _world.Knows(reference, p.Slot));
    }

    /// <summary>
    /// Sends one object to a player (0x4CDA80): a _POS create if the player doesn't have it yet, otherwise a _POS
    /// update, with origin 0.
    /// </summary>
    private void SendObject(Player player, int reference)
    {
        if (_world.PositionBody(reference) is not { } body)
        {
            return;
        }
        var type = _world.Knows(reference, player.Slot) ? WorldCache.UpdatePos : WorldCache.CreatePos;
        Send(player, type, body);
        _world.MarkKnown(reference, player.Slot);
    }

    /// <summary>
    /// Sends one object to a player without its position (0x4CD8D0), a creature's equipment for instance: a create
    /// if the player doesn't have it yet, otherwise an update, with origin 0.
    /// </summary>
    private void SendItem(Player player, int reference)
    {
        if (_world.PlainBody(reference) is { } body)
        {
            Send(player, _world.Knows(reference, player.Slot) ? WorldCache.Update : WorldCache.Create, body);
            _world.MarkKnown(reference, player.Slot);
        }
    }

    private void OnChat(Player player, ushort type, ReadOnlySpan<byte> body)
    {
        var text = ReadUtf16(body.Length > 4 ? body[4..] : []);
        if (text.Length == 0)
        {
            return;
        }
        player.LastActivity = Ticks;
        player.IdleWarned = false;
        Log.Info($"#{player.Slot} {player.Name}: {text}");
        // The original takes the speaker from the message's origin field; using the connection's slot instead
        // keeps players from speaking in someone else's name.
        var chat = ChatBody(0, text);
        var bit = 1u << (player.Slot - 1);
        Broadcast(type, chat, player.Slot, p => (p.ChatIgnoreMask & bit) == 0);
    }

    /// <summary>0x003: the body's first dword is a slot, 0x11 for the server, or a lobby id.</summary>
    private void OnPrivateChat(Player player, ReadOnlySpan<byte> body)
    {
        if (body.Length < 6)
        {
            return;
        }
        var target = BinaryPrimitives.ReadInt32LittleEndian(body);
        var text = ReadUtf16(body[4..]);
        Player? to = target switch
        {
            >= 1 and <= 16 => _slots[target],
            > 16 => Players.FirstOrDefault(p => p.LobbyId == target),
            _ => null,
        };
        if (to is null || !to.IsReady)
        {
            return;
        }
        Log.Info($"#{player.Slot} {player.Name} -> #{to.Slot} {to.Name}: {text}");
        Send(to, MessageType.ChatPrivate, ChatBody(to.Slot, text), player.Slot);
    }

    /// <summary>A chat line from the server itself (origin 0 is shown as a system message).</summary>
    private void SendSystemChat(Player player, string text) =>
        Send(player, MessageType.ChatPublic, ChatBody(0, text), origin: 0);

    public void BroadcastSystemChat(string text)
    {
        foreach (var p in Players.Where(p => p.IsReady))
        {
            SendSystemChat(p, text);
        }
    }

    private static byte[] ChatBody(int target, string text)
    {
        var body = new byte[ChatBodySize];
        BinaryPrimitives.WriteInt32LittleEndian(body, target);
        var max = (ChatBodySize - 4) / 2 - 1;
        Encoding.Unicode.GetBytes(text.Length > max ? text[..max] : text, body.AsSpan(4));
        return body;
    }

    /// <summary>
    /// 0x015 a player, 0x016 the host started the game and is loading the world (0x4C9ABD). The host's start
    /// makes the session "starting" (flag 0x10000) until it is in the world.
    /// </summary>
    private void OnStartedGame(Player player, GameMessage message)
    {
        player.State = PlayerState.Approved;
        if (message.Type == StartedGameHost)
        {
            // Only the host's start goes to the others (recorded from the original).
            Starting = true;
            Log.Info($"{player} started the game ({_options.Mode}, {_options.Level})");
            Relay(player, message);
            Changed?.Invoke();
        }
    }

    /// <summary>The host started the game but is not in the world yet (session flag 0x10000).</summary>
    public bool Starting { get; private set; }

    /// <summary>
    /// 0x017 a player, 0x018 the host entered the world (0x4C9F72). The host's message carries the number of
    /// sectors; from then on the session is running and every other player gets refs to create objects.
    /// </summary>
    private void OnEnteredWorld(Player player, GameMessage message)
    {
        player.State = PlayerState.InGame;
        player.LastActivity = Ticks;
        player.EnteredAt = Ticks;
        if (message.Type == EnteredWorldHost && message.Body.Length >= 4)
        {
            WorldSectors = BinaryPrimitives.ReadInt32LittleEndian(message.Body);
            Running = true;
            Starting = false;
            Log.Info($"Host: the world has {WorldSectors} sectors; {player} is in the game, joiners may follow");
            foreach (var p in Players)
            {
                if (p.IsReady && !p.IsHost)
                {
                    GrantRefs(p, JoinerRefs);
                }
            }
            // Everyone, the host included, gets an empty 0x018 in the host's name.
            var announce = GameMessage.Create(EnteredWorldHost, [], player.Slot);
            foreach (var p in Players.Where(p => p.IsReady))
            {
                Send(p, (byte[])announce.Clone());
            }
            Changed?.Invoke();
        }
        else
        {
            // Every object goes to the players that lack it (UpdateSector, 0x4CD040, ref by ref), then the 0x017 back
            // to the player alone.
            foreach (var reference in _world.References())
            {
                UpdateObject(reference);
            }
            Send(player, EnteredWorld, [], player.Slot);
        }
    }

    public int WorldSectors { get; private set; }

    /// <summary>The host is in the world (session flag 0x80).</summary>
    public bool Running { get; private set; }

    public ServerFlags Flags
    {
        get
        {
            var flags = _options.Flags;
            if (Password.Length > 0)
            {
                flags |= ServerFlags.HasPassword;
            }
            if (Running)
            {
                flags |= ServerFlags.Running;
            }
            if (Starting)
            {
                flags |= ServerFlags.Starting;
            }
            if (Locked)
            {
                flags |= ServerFlags.Locked;
            }
            if (_savegame)
            {
                flags |= ServerFlags.HasSavegame;
            }
            return flags;
        }
    }

    /// <summary>
    /// 0x041 (queued for every approved player): the first time sync request, 0x043 {0, server time, server time,
    /// last round trip}; the original fills both time fields from its clock.
    /// </summary>
    private void StartTimeSync(Player player)
    {
        Span<byte> body = stackalloc byte[16];
        var now = Now;
        BinaryPrimitives.WriteUInt32LittleEndian(body[4..], now);
        BinaryPrimitives.WriteUInt32LittleEndian(body[8..], now);
        BinaryPrimitives.WriteInt32LittleEndian(body[12..], player.RoundTrip);
        Send(player, MessageType.TimeSync, body);
    }

    /// <summary>
    /// The calendar goes to a player on joining and with every 0x148 once it is in the world (0x4D4230); the
    /// original has no timer for it.
    /// </summary>
    private void SendCalendar(Player player)
    {
        var body = _calendar.ToMessageBody();
        _parties.Write(body.AsSpan(CalendarPartyInfo), player.Slot);
        Send(player, MessageType.Calendar, body, origin: 0);
    }

    /// <summary>0x043 from a client: answered with 0x044 {its two dwords, server time}.</summary>
    private void OnTimeSync(Player player, ReadOnlySpan<byte> body)
    {
        Span<byte> reply = stackalloc byte[12];
        body[..8].CopyTo(reply);
        BinaryPrimitives.WriteUInt32LittleEndian(reply[8..], Now);
        Send(player, MessageType.TimeSyncReply, reply);
    }

    private void ForwardByLobbyId(Player player, GameMessage message)
    {
        var lobbyId = BinaryPrimitives.ReadInt32LittleEndian(message.Body);
        var to = Players.FirstOrDefault(p => p.IsReady && p.LobbyId == lobbyId);
        if (to is not null)
        {
            Send(to, message.Type, message.Body, player.Slot);
        }
    }

    /// <summary>0x153: hands out object refs, answered with 0x153 {u32 refs[]} (0x4D6110).</summary>
    private void GrantRefs(Player player, int count)
    {
        if (count <= 0 || count >= ObjectRefs.End)
        {
            return;
        }
        var refs = _refs.Allocate(player.Slot, count);
        if (refs is null)
        {
            Log.Error($"Out of object refs: {player} asked for {count}, {_refs.FreeCount} left");
            return;
        }
        var body = new byte[refs.Length * 4];
        for (var i = 0; i < refs.Length; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(i * 4), refs[i]);
        }
        Send(player, MessageType.RequestRefs, body);
        Log.Debug($"{player} requested {count} free object refs ({refs[0]}-{refs[^1]})");
    }

    /// <summary>0x155: the player already uses these refs (a savegame's objects).</summary>
    private void OnClaimRefs(Player player, ReadOnlySpan<byte> body)
    {
        var refs = new int[body.Length / 4];
        for (var i = 0; i < refs.Length; i++)
        {
            refs[i] = BinaryPrimitives.ReadInt32LittleEndian(body[(i * 4)..]);
        }
        _refs.Claim(player.Slot, refs);
        Log.Debug($"{player} has taken {refs.Length} refs by force");
    }

    /// <summary>0x154 {u32 lowest, u32 count}: answered with {u32 first, u32 count} (0x4C4B10).</summary>
    private void OnRequestTriggers(Player player, ReadOnlySpan<byte> body)
    {
        var lowest = BinaryPrimitives.ReadUInt32LittleEndian(body);
        var count = BinaryPrimitives.ReadUInt32LittleEndian(body[4..]);
        if (lowest > _lastTrigger)
        {
            _lastTrigger = lowest;
        }
        Span<byte> reply = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(reply, _lastTrigger + 1);
        BinaryPrimitives.WriteUInt32LittleEndian(reply[4..], count);
        _lastTrigger += count;
        Send(player, MessageType.RequestTriggers, reply);
        Log.Debug($"{player} requested {count} free triggers, last used is now {_lastTrigger}");
    }

    /// <summary>0x156 / 0x157 {u32 slot, u32 reason}: only the host may kick (0x4C4A5B).</summary>
    private void OnKickRequest(Player player, ushort type, ReadOnlySpan<byte> body)
    {
        if (!player.IsHost)
        {
            SendError(player, NotAllowedError);
            return;
        }
        var slot = BinaryPrimitives.ReadInt32LittleEndian(body);
        var reason = BinaryPrimitives.ReadInt32LittleEndian(body[4..]);
        if (slot is < 1 or > 16 || _slots[slot] is not { } target || target == player)
        {
            return;
        }
        Log.Info(type == MessageType.Kick
            ? $"#{slot} kicked from the game by the host (reason {reason})"
            : $"#{slot} kicked quietly by the host (reason {reason})");
        RemovePlayer(target, "kicked by the host", notifyConnection: true);
    }
}
