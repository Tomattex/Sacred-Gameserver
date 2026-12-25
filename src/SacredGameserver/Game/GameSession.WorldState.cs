using System.Buffers.Binary;
using SacredGameserver.Logging;
using SacredGameserver.Protocol.Game;

namespace SacredGameserver.Game;

public sealed partial class GameSession
{
    /// <summary>The order the original answers 0x1B5 in (0x4C4C86: 0x4D1470, 0x4D1AB0, 0x4D1FD0, 0x4D2510).</summary>
    private static readonly ushort[] WorldStateTypes = [0x1B2, 0x1B4, 0x1B3, 0x1B1];

    private readonly WorldState _worldState = new();
    private RegionKills _regionKills = new();
    private HuntLists _hunt = new();

    // Announcements of a hunted creature's kill (0x4C647E): 0x1A1 {u32 type} the killer got the last one,
    // 0x19F {u32 type} one more of it, 0x19E {u32 0x10, u32 3, u32 text} a message for the others nearby.
    private const ushort HuntDone = 0x1A1;
    private const ushort HuntCounted = 0x19F;
    private const ushort HuntMessage = 0x19E;
    private const uint HuntDoneText = 0x44DF;

    /// <summary>0x1D2 {u32 ref, u32 type}: a creature changes its type (0x4C7FB5).</summary>
    private const ushort ChangeType = 0x1D2;

    /// <summary>
    /// 0x1B1..0x1B4: a loading client uploads the world's state (quests, triggers, ...; up to a megabyte each). The
    /// original takes any client's, each time, into its own state and passes nothing on. A 0x1B4's sector flags mark
    /// sectors whose scripts ran (0x400) and that the uploader has loaded (0x800).
    /// </summary>
    private void OnWorldState(Player player, ushort type, ReadOnlySpan<byte> body)
    {
        if (!_worldState.Read(type, body.ToArray(), out var sectorFlags))
        {
            Log.Warning($"{player}: {MessageType.Name(type)} of {body.Length} bytes is cut short, ignored");
            return;
        }
        if (type == 0x1B1)
        {
            _hunt.ReadWorldState(body);
        }
        foreach (var (sector, flags) in sectorFlags.Where(s => SectorMap.IsValid(s.Sector)))
        {
            if ((flags & 0x400) != 0)
            {
                _sectors.MarkInitialized(sector);
            }
            if ((flags & 0x800) != 0)
            {
                _sectors.MarkLoaded(sector, player.Slot);
            }
        }
        Log.Debug($"{player} uploaded {MessageType.Name(type)}, {body.Length} bytes");
    }

    /// <summary>
    /// 0x1B5, empty: a player entering the world asks for its state; it gets the four messages (of those uploaded),
    /// origin 0, serialized from the server's state as the original does.
    /// </summary>
    private void OnWorldStateRequest(Player player)
    {
        foreach (var type in WorldStateTypes.Where(_worldState.Has))
        {
            var body = type switch
            {
                0x1B1 => _worldState.Write1B1(_hunt),
                0x1B2 => _worldState.Write1B2(_regionKills),
                0x1B3 => _worldState.Write1B3(),
                _ => _worldState.Write1B4(),
            };
            Send(player, type, body);
        }
        Log.Info($"Sent the world state to {player}");
    }

    /// <summary>
    /// 0x17D {u32 ref, u32, u32 area}: a creature was killed (0x4C647E). If the server has it, it is a creature and
    /// not destroyed, the kill counts for the area's region and every player in the world, the killer included,
    /// gets 0x17E {u32 monsters left, u32 region}; then the kill counts in the quest list of creatures to hunt.
    /// In any case the message goes on: a hero's death to the players in the world (0x4C66F9), a creature's to those
    /// around it (0x4C6702). Without it they would see it alive until its owner's next update.
    /// </summary>
    private void OnKill(Player player, GameMessage message)
    {
        var body = message.Body;
        var reference = BinaryPrimitives.ReadInt32LittleEndian(body);
        var area = BinaryPrimitives.ReadInt32LittleEndian(body[8..]);
        if (_world.TypeOf(reference) is { } type && IsLiveCreature(reference))
        {
            _world.MarkDead(reference);
            CountKill(player, message, reference, type, area);
        }
        PassOn(player, message);
    }

    private void CountKill(Player player, GameMessage message, int reference, uint type, int area)
    {
        if (area != 0 && reference > 16)
        {
            var (left, region) = _regionKills.Kill(area);
            Span<byte> counter = stackalloc byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(counter, left);
            BinaryPrimitives.WriteInt32LittleEndian(counter[4..], region);
            Multicast(MessageType.RegionKills, counter, 0, p => p.State == PlayerState.InGame);
        }
        AnnounceHuntKill(player, OriginOf(player, message), reference, type);
    }

    /// <summary>
    /// A kill in the creature list (0x4C6588): the last of its type gets the killer 0x1A1, everyone in the world the
    /// new list (0x1D3) and the others near the creature 0x19E; one of several gets everyone the list and those near
    /// the creature, the killer included, 0x19F. Near: in the world with the creature's sector loaded.
    /// </summary>
    private void AnnounceHuntKill(Player killer, int origin, int reference, uint type)
    {
        var result = _hunt.Kill(type);
        if (result == HuntResult.NotHunted)
        {
            return;
        }
        Span<byte> typeBody = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(typeBody, type);
        var sector = _world.FlagsAndSector(reference).Sector;
        Func<Player, bool> near = SectorMap.IsValid(sector)
            ? p => p.State == PlayerState.InGame && (_sectors.Players(sector) & (1 << (p.Slot - 1))) != 0
            : p => _world.Knows(reference, p.Slot);
        Log.Info($"{killer} killed hunted creature type {type} ({result})");
        if (result == HuntResult.Done)
        {
            Send(killer, HuntDone, typeBody);
        }
        Multicast(HuntLists.SetCreatures, _hunt.Creatures, origin, p => p.State == PlayerState.InGame);
        if (result == HuntResult.Done)
        {
            Span<byte> text = stackalloc byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(text, 0x10);
            BinaryPrimitives.WriteUInt32LittleEndian(text[4..], 3);
            BinaryPrimitives.WriteUInt32LittleEndian(text[8..], HuntDoneText);
            Multicast(HuntMessage, text, origin, p => p != killer && near(p));
        }
        else
        {
            Multicast(HuntCounted, typeBody, origin, near);
        }
    }
}
