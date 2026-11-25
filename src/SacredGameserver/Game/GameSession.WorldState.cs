using System.Buffers.Binary;
using SacredGameserver.Logging;
using SacredGameserver.Protocol.Game;

namespace SacredGameserver.Game;

public sealed partial class GameSession
{
    /// <summary>The order the original answers 0x1B5 in (0x4C4C86: 0x4D1470, 0x4D1AB0, 0x4D1FD0, 0x4D2510).</summary>
    private static readonly ushort[] WorldStateTypes = [0x1B2, 0x1B4, 0x1B3, 0x1B1];

    private readonly Dictionary<ushort, byte[]> _worldState = [];
    private readonly RegionKills _regionKills = new();

    /// <summary>
    /// 0x1B1..0x1B4: a loading client uploads the world's state (quests, triggers, ...; up to a megabyte each). The
    /// original parses them into its own state and passes nothing on; this server keeps the last of each.
    /// </summary>
    private void OnWorldState(Player player, ushort type, ReadOnlySpan<byte> body)
    {
        _worldState[type] = body.ToArray();
        Log.Debug($"{player} uploaded {MessageType.Name(type)}, {body.Length} bytes");
    }

    /// <summary>
    /// 0x1B5, empty: a player entering the world asks for its state; it gets the four messages, origin 0. The
    /// original serializes its own state, which differs from the upload in places; this server sends the upload.
    /// </summary>
    private void OnWorldStateRequest(Player player)
    {
        foreach (var type in WorldStateTypes)
        {
            if (_worldState.TryGetValue(type, out var body))
            {
                Send(player, type, body);
            }
        }
        Log.Info($"Sent the world state to {player}");
    }

    /// <summary>
    /// 0x17D {u32 ref, u32, u32 area}: a creature was killed (0x4C647E). If the server has the creature, the kill
    /// counts for the area's region and every player in the world, the killer included, gets 0x17E {u32 monsters
    /// left, u32 region}. The original also updates its copy of the creature and announces some special ones.
    /// </summary>
    private void OnKill(Player player, ReadOnlySpan<byte> body)
    {
        var reference = BinaryPrimitives.ReadInt32LittleEndian(body);
        var area = BinaryPrimitives.ReadInt32LittleEndian(body[8..]);
        if (!_world.Contains(reference) || area == 0 || reference <= 16)
        {
            return;
        }
        var (left, region) = _regionKills.Kill(area);
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(counter, left);
        BinaryPrimitives.WriteInt32LittleEndian(counter[4..], region);
        foreach (var p in Players.Where(p => p.State == PlayerState.InGame))
        {
            Send(p, MessageType.RegionKills, counter);
        }
    }
}
