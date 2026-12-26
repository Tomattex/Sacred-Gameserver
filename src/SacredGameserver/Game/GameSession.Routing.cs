using System.Buffers.Binary;
using SacredGameserver.Logging;
using SacredGameserver.Protocol.Game;

namespace SacredGameserver.Game;

public sealed partial class GameSession
{
    /// <summary>
    /// Who gets a message the original passes on: the modes of its Broadcast (0x4D3EA0). Every mode skips the sender
    /// and takes only accepted players.
    /// </summary>
    private enum Route : byte
    {
        /// <summary>Not passed on.</summary>
        Nobody,

        /// <summary>Mode 1: every player.</summary>
        Everyone,

        /// <summary>Mode 2: the players in the world.</summary>
        InWorld,

        /// <summary>Mode 3: the players in the world with the object's sector loaded.</summary>
        SectorLoaded,

        /// <summary>Mode 4: the players in the world without the object's sector loaded.</summary>
        SectorNotLoaded,

        /// <summary>Mode 5: the sender's party, if it has two members or more; in the world or not.</summary>
        Party,

        /// <summary>Mode 6: the players that have the object.</summary>
        KnowsObject,

        /// <summary>Mode 7: the players in the world whose hero is in the object's sector.</summary>
        HeroInSector,

        /// <summary>Mode 8: the players in the world with the object's sector loaded that have the object.</summary>
        SectorAndKnown,

        /// <summary>The player in the slot the body starts with, the sender too; any other slot: nobody (0x4C69C0).</summary>
        ToSlot,

        /// <summary>As <see cref="ToSlot"/>, but slot 0 means the players in the world (0x4C9942).</summary>
        ToSlotOrInWorld,
    }

    /// <summary>The object a route's sector and known-players tests are about.</summary>
    private enum RouteObject : byte
    {
        /// <summary>The body's first dword.</summary>
        First,

        /// <summary>The body's second dword.</summary>
        Second,

        /// <summary>The sender's hero.</summary>
        SenderHero,
    }

    /// <param name="NeedsObject">The original drops the message unless the body's first dword is an object.</param>
    private readonly record struct Relaying(Route Route, RouteObject Object = RouteObject.First, bool NeedsObject = false);

    /// <summary>
    /// How the original's handlers (main loop 0x4C3F20) pass on the messages this server only relays; a type not
    /// listed goes to the players in the world (0x4CC582).
    /// </summary>
    private static readonly Dictionary<ushort, Relaying> Relays = new()
    {
        // Lobby and connection events the original queues for itself; it acts on a client's copy as if it were its
        // own (0x029 loads a character, 0x118 quits), so they go nowhere here.
        [0x029] = new(Route.Nobody),
        [0x032] = new(Route.Nobody),
        [0x042] = new(Route.Nobody),
        [0x045] = new(Route.Nobody),
        [0x10C] = new(Route.Nobody),
        [0x118] = new(Route.Nobody),

        // Answered in Dispatch; these keep one too short to answer from being passed on.
        [0x006] = new(Route.Nobody),
        [0x007] = new(Route.Nobody),
        [0x009] = new(Route.Nobody),
        [0x00A] = new(Route.Nobody),
        [0x021] = new(Route.Nobody),
        [0x15B] = new(Route.Nobody),

        // Answered by the server from state this one doesn't keep (0x040 the sector's weather), or only kept by
        // the server: timers (0x10E, 0x10F), the sender's taskbar and inventory (0x129..0x12C, 0x130, 0x13E, 0x13F,
        // 0x144), a portal (0x131), the player's statistics (0x14F), object flags (0x176).
        [0x040] = new(Route.Nobody),
        [0x10E] = new(Route.Nobody),
        [0x10F] = new(Route.Nobody),
        [0x129] = new(Route.Nobody),
        [0x12A] = new(Route.Nobody),
        [0x12B] = new(Route.Nobody),
        [0x12C] = new(Route.Nobody),
        [0x130] = new(Route.Nobody),
        [0x131] = new(Route.Nobody),
        [0x13E] = new(Route.Nobody),
        [0x13F] = new(Route.Nobody),
        [0x144] = new(Route.Nobody),
        [0x14F] = new(Route.Nobody),
        [0x176] = new(Route.Nobody),

        [0x151] = new(Route.Everyone),

        // Doors (0x111, 0x112), chests (0x18C, 0x18D), the pingpong minigame (0x1A4, 0x1A5) and 0x199, 0x19B go
        // around the sender's hero.
        [0x111] = new(Route.SectorLoaded, RouteObject.SenderHero, NeedsObject: true),
        [0x112] = new(Route.SectorLoaded, RouteObject.SenderHero, NeedsObject: true),
        [0x12D] = new(Route.SectorLoaded),
        [0x15C] = new(Route.SectorLoaded),
        [0x18C] = new(Route.SectorLoaded, RouteObject.SenderHero, NeedsObject: true),
        [0x18D] = new(Route.SectorLoaded, RouteObject.SenderHero, NeedsObject: true),
        [0x199] = new(Route.SectorLoaded, RouteObject.SenderHero),
        [0x19B] = new(Route.SectorLoaded, RouteObject.SenderHero),
        [0x1A4] = new(Route.SectorLoaded, RouteObject.SenderHero, NeedsObject: true),
        [0x1A5] = new(Route.SectorLoaded, RouteObject.SenderHero, NeedsObject: true),

        [0x128] = new(Route.Party, NeedsObject: true),
        [0x145] = new(Route.Party),

        [0x114] = new(Route.KnowsObject),
        [0x127] = new(Route.KnowsObject, NeedsObject: true),
        [0x12E] = new(Route.KnowsObject),
        [0x173] = new(Route.KnowsObject),
        [0x175] = new(Route.KnowsObject),
        [0x177] = new(Route.KnowsObject, RouteObject.Second),
        [0x17A] = new(Route.KnowsObject),
        [0x1A6] = new(Route.KnowsObject, NeedsObject: true),
        [0x1A9] = new(Route.KnowsObject, NeedsObject: true),

        [0x14C] = new(Route.HeroInSector, RouteObject.SenderHero),

        [0x141] = new(Route.SectorAndKnown, RouteObject.SenderHero),

        [0x113] = new(Route.SectorAndKnown),
        [0x119] = new(Route.SectorAndKnown),
        [0x11C] = new(Route.SectorAndKnown),
        [0x11D] = new(Route.SectorAndKnown),
        [0x11E] = new(Route.SectorAndKnown, NeedsObject: true),
        [0x11F] = new(Route.SectorAndKnown),
        [0x120] = new(Route.SectorAndKnown),
        [0x121] = new(Route.SectorAndKnown),
        [0x126] = new(Route.SectorAndKnown),
        [0x12F] = new(Route.SectorAndKnown),
        [0x13C] = new(Route.SectorAndKnown),
        [0x140] = new(Route.SectorAndKnown, NeedsObject: true),
        [0x146] = new(Route.SectorAndKnown, NeedsObject: true),
        [0x147] = new(Route.SectorAndKnown, NeedsObject: true),
        [0x15E] = new(Route.SectorAndKnown),
        [0x160] = new(Route.SectorAndKnown),
        [0x161] = new(Route.SectorAndKnown),
        [0x162] = new(Route.SectorAndKnown, NeedsObject: true),
        [0x163] = new(Route.SectorAndKnown),
        [0x164] = new(Route.SectorAndKnown),
        [0x165] = new(Route.SectorAndKnown, NeedsObject: true),
        [0x170] = new(Route.SectorAndKnown),
        [0x174] = new(Route.SectorAndKnown),
        [0x178] = new(Route.SectorAndKnown),
        [0x179] = new(Route.SectorAndKnown, NeedsObject: true),
        [0x17B] = new(Route.SectorAndKnown),
        [0x17C] = new(Route.SectorAndKnown),
        [0x17D] = new(Route.SectorAndKnown),
        [0x183] = new(Route.SectorAndKnown),

        [0x180] = new(Route.ToSlot),
        [0x18E] = new(Route.ToSlotOrInWorld),
        [0x18F] = new(Route.ToSlotOrInWorld),
        [0x190] = new(Route.ToSlotOrInWorld),
        [0x191] = new(Route.ToSlotOrInWorld),
        [0x192] = new(Route.ToSlotOrInWorld),
        [0x193] = new(Route.ToSlotOrInWorld),
        [0x194] = new(Route.ToSlotOrInWorld),
        [0x195] = new(Route.ToSlotOrInWorld),
    };

    /// <summary>Passes a message on to the players the original sends it to, unchanged, with its origin.</summary>
    private void PassOn(Player sender, GameMessage message)
    {
        var body = message.Body;
        var relaying = Relays.GetValueOrDefault(message.Type, new Relaying(Route.InWorld));
        var first = body.Length >= 4 ? BinaryPrimitives.ReadInt32LittleEndian(body) : 0;
        if (relaying.NeedsObject && !_world.Contains(first))
        {
            Log.Debug($"{sender}: {MessageType.Name(message.Type)} for #{first}, which doesn't exist, dropped");
            return;
        }
        TrackPosition(message.Type, body);

        var route = relaying.Route;
        if (message.Type is 0x15E or 0x160 or MessageType.Kill && first is >= 1 and <= 16)
        {
            // A hero mounting or dismounting (0x4C6B18) or dying (0x4C66F9): every player in the world.
            route = Route.InWorld;
        }
        var reference = relaying.Object switch
        {
            RouteObject.Second => body.Length >= 8 ? BinaryPrimitives.ReadInt32LittleEndian(body[4..]) : 0,
            RouteObject.SenderHero => sender.Slot,
            _ => first,
        };

        var origin = OriginOf(sender, message);
        switch (route)
        {
            case Route.Nobody:
                return;
            case Route.ToSlot or Route.ToSlotOrInWorld when first is >= 1 and <= 16:
                if (_slots[first] is { IsReady: true } to)
                {
                    Send(to, message.Type, body, origin);
                }
                return;
            case Route.ToSlotOrInWorld when first == 0:
                route = Route.InWorld;
                break;
            case Route.ToSlot or Route.ToSlotOrInWorld:
                return;
        }
        SendTo(route, reference, sender, toSender: false, message.Type, body, origin);
    }

    /// <summary>Sends a message to the players a route reaches.</summary>
    private void SendTo(Route route, int reference, Player sender, bool toSender, ushort type, ReadOnlySpan<byte> body, int origin)
    {
        var bytes = GameMessage.Create(type, body, origin);
        foreach (var p in Recipients(route, reference, sender, toSender))
        {
            Send(p, (byte[])bytes.Clone());
        }
    }

    /// <summary>
    /// The players a route reaches (0x4D3EA0), the sender only if <paramref name="toSender"/>; without a sector, the
    /// sector routes become mode 6 (0x4D3FC1).
    /// </summary>
    private IEnumerable<Player> Recipients(Route route, int reference, Player sender, bool toSender = false)
    {
        var sector = 0;
        if (route is Route.SectorLoaded or Route.SectorNotLoaded or Route.HeroInSector or Route.SectorAndKnown)
        {
            sector = SectorOf(reference);
            if (sector == 0)
            {
                route = Route.KnowsObject;
            }
        }
        foreach (var p in Players)
        {
            if (p == sender && !toSender || !p.IsReady)
            {
                continue;
            }
            var inWorld = p.State == PlayerState.InGame;
            var takes = route switch
            {
                Route.Everyone => true,
                Route.InWorld => inWorld,
                Route.Party => _parties.SameParty(sender.Slot, p.Slot),
                Route.SectorLoaded => inWorld && _sectors.IsLoaded(sector, p.Slot),
                Route.SectorNotLoaded => inWorld && !_sectors.IsLoaded(sector, p.Slot),
                Route.KnowsObject => _world.Knows(reference, p.Slot),
                Route.HeroInSector => inWorld && HeroSector(p.Slot) == sector,
                Route.SectorAndKnown => inWorld && _sectors.IsLoaded(sector, p.Slot) && _world.Knows(reference, p.Slot),
                _ => false,
            };
            if (takes)
            {
                yield return p;
            }
        }
    }

    /// <summary>
    /// The sector Broadcast takes for an object (0x4D3EDC): its own, a rider's mount's, for anything else that is
    /// carried (ethereal) or nowhere its owner's hero's; 0 for none.
    /// </summary>
    private int SectorOf(int reference)
    {
        if (!_world.Contains(reference))
        {
            return reference is >= 1 and <= 16 ? HeroSector(reference) : 0;
        }
        var (flags, sector) = _world.FlagsAndSector(reference);
        if ((flags & WorldCache.Ethereal) != 0)
        {
            sector = _world.PairedWith(reference) is var mount and not 0 ? _world.FlagsAndSector(mount).Sector : 0;
        }
        if (SectorMap.IsValid(sector))
        {
            return sector;
        }
        return _world.OwnerOf(reference) is >= 1 and <= 16 and var owner ? HeroSector(owner) : 0;
    }

    /// <summary>
    /// The sector of a player's hero (0x495DC0): where it last moved to, else where its mount is, else the one the
    /// player's last 0x148 is centred on.
    /// </summary>
    private int HeroSector(int slot)
    {
        var (_, sector) = _world.FlagsAndSector(slot);
        if (!SectorMap.IsValid(sector) && _world.PairedWith(slot) is var mount and not 0)
        {
            sector = _world.FlagsAndSector(mount).Sector;
        }
        if (!SectorMap.IsValid(sector))
        {
            sector = _slots[slot]?.Sector ?? 0;
        }
        return SectorMap.IsValid(sector) ? sector : 0;
    }

    /// <summary>
    /// A hero entering the world is protected (creature +0x200 bit 0x80000): its client never lifts that, the server
    /// does in its copy after 10 s (0x4CBDC1, internal 0x103), and the others learn it when they next get the hero.
    /// </summary>
    private void EndProtection(long now)
    {
        foreach (var p in Players.Where(p => p.State == PlayerState.InGame && now - p.EnteredAt > EntryProtection))
        {
            _world.EndProtection(p.Slot);
        }
    }

    /// <summary>
    /// Once a second (0x4DC478, internal 0x104 at 0x4CBEB1), each hero that moved goes as 0x169 {u32 ref, u32 type,
    /// i32 x, i32 y, u32 layer, u32 sector, data} with origin 0 to the players in the world that don't have its
    /// sector loaded (mode 4), who get no 0x161..0x163 of it, and then its mount.
    /// </summary>
    private void SendMovedHeroes()
    {
        foreach (var p in Players.Where(p => p.State == PlayerState.InGame && p.HeroMoved).ToList())
        {
            p.HeroMoved = false;
            var mount = _world.PairedWith(p.Slot);
            if (_world.PositionBody(p.Slot) is { } body)
            {
                SendTo(Route.SectorNotLoaded, mount != 0 ? mount : p.Slot, p, toSender: false, WorldCache.UpdatePos, body, 0);
            }
            if (IsLiveObject(mount) && _world.PositionBody(mount) is { } carrier)
            {
                SendTo(Route.SectorNotLoaded, mount, p, toSender: false, WorldCache.UpdatePos, carrier, 0);
            }
        }
    }

    /// <summary>
    /// Movements carry the object's new position {i32 x, i32 y, u32 layer, u32 sector}: 0x161 and 0x163 after a
    /// dword of flags, 0x162, 0x146, 0x165, 0x179 and an attack, 0x17B or 0x17C (0x4D33F0), right after the ref
    /// (0x4969D0, 0x4964A5). Only a creature's copy moves; any other object stays where it was created, but for an item that
    /// lands, 0x146 (checked against the original).
    /// </summary>
    private void TrackPosition(ushort type, ReadOnlySpan<byte> body)
    {
        var offset = type switch
        {
            0x161 or 0x163 => 8,
            0x162 or 0x146 or 0x165 or 0x179 or 0x17B or 0x17C => 4,
            _ => 0,
        };
        if (offset == 0 || body.Length < offset + 16)
        {
            return;
        }
        var reference = BinaryPrimitives.ReadInt32LittleEndian(body);
        if (!ObjectTypes.IsCreature(_world.TypeOf(reference) ?? 0))
        {
            if (type == 0x146 && body.Length >= 24)
            {
                _world.Land(
                    reference,
                    BinaryPrimitives.ReadInt32LittleEndian(body[4..]),
                    BinaryPrimitives.ReadInt32LittleEndian(body[8..]),
                    BinaryPrimitives.ReadUInt32LittleEndian(body[12..]),
                    BinaryPrimitives.ReadUInt16LittleEndian(body[16..]),
                    BinaryPrimitives.ReadSingleLittleEndian(body[20..]));
            }
            return;
        }
        if (type is 0x146 or 0x165 or 0x179)
        {
            if (body.Length >= 24)
            {
                _world.Land(
                    reference,
                    BinaryPrimitives.ReadInt32LittleEndian(body[4..]),
                    BinaryPrimitives.ReadInt32LittleEndian(body[8..]),
                    BinaryPrimitives.ReadUInt32LittleEndian(body[12..]),
                    BinaryPrimitives.ReadUInt16LittleEndian(body[16..]),
                    BinaryPrimitives.ReadSingleLittleEndian(body[20..]),
                    inMotion: type != 0x146);
                _world.SetState(type, body);
            }
            return;
        }
        // The player of the hero that moved, or that rides the horse that did (0x495F80; player +0x79); the players far
        // from it hear of it within a second.
        var hero = ObjectTypes.IsHorse(_world.TypeOf(reference) ?? 0) ? _world.PairedWith(reference) : reference;
        if (type is 0x161 or 0x162 or 0x163 && hero is >= 1 and <= 16 && _slots[hero] is { } rider)
        {
            rider.HeroMoved = true;
        }
        _world.SetMovement(type, body);
        _world.Move(
            reference,
            BinaryPrimitives.ReadInt32LittleEndian(body[offset..]),
            BinaryPrimitives.ReadInt32LittleEndian(body[(offset + 4)..]),
            BinaryPrimitives.ReadUInt32LittleEndian(body[(offset + 8)..]),
            BinaryPrimitives.ReadInt32LittleEndian(body[(offset + 12)..]));
        if (type is 0x161 or 0x162 or 0x163 or 0x17B or 0x17C)
        {
            _world.MovePair(type, reference);
        }
    }
}
