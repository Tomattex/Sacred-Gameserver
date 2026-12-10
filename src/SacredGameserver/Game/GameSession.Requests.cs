using System.Buffers.Binary;
using SacredGameserver.Logging;
using SacredGameserver.Protocol.Game;
using SacredGameserver.Protocol.Lobby;

namespace SacredGameserver.Game;

/// <summary>Session requests from the players, which the original answers itself instead of passing them on.</summary>
public sealed partial class GameSession
{
    /// <summary>0x009 code: the player may not ask for that (0x4C4A6D).</summary>
    private const uint NotAllowedError = 0x64;

    private const int PlayerRecordSize = 0x342;

    private bool _savegame;

    /// <summary>The host locked the session: nobody else may join (session flag 0x4).</summary>
    public bool Locked { get; private set; }

    /// <summary>A player paused the session: the clock and the idle kick stand still.</summary>
    public bool Paused { get; private set; }

    // 0x009 codes for every player when the lobby goes away and comes back (UI_ERROR_SERVER_LOSTLOBBY,
    // UI_ERROR_SERVER_RECONNECT2LOBBY).
    private const uint LobbyLostError = 0x15;
    private const uint LobbyBackError = 0x16;

    /// <summary>The lobby connection was lost (0x4CB901): every player gets 0x009 {0x15}.</summary>
    public void LobbyLost()
    {
        Log.Warning("Lost the connection to the lobby server");
        Multicast(MessageType.Error, BitConverter.GetBytes(LobbyLostError), 0, _ => true);
    }

    /// <summary>Logged in again after losing the lobby (0x4CB899): every player gets 0x009 {0x16}.</summary>
    public void LobbyBack()
    {
        Log.Info("Back at the lobby server");
        Multicast(MessageType.Error, BitConverter.GetBytes(LobbyBackError), 0, _ => true);
    }

    private void SendError(Player player, uint code, int origin = 0) =>
        Send(player, MessageType.Error, BitConverter.GetBytes(code), origin);

    /// <summary>0x007 / 0x006 {u32 slot}: the sender ignores / no longer ignores that player's chat (0x4CAACD).</summary>
    private void OnIgnoreChat(Player player, ushort type, ReadOnlySpan<byte> body)
    {
        var bit = 1u << ((BinaryPrimitives.ReadInt32LittleEndian(body) - 1) & 31);
        player.ChatIgnoreMask = type == 0x007 ? player.ChatIgnoreMask | bit : player.ChatIgnoreMask & ~bit;
    }

    /// <summary>
    /// 0x009 {u32 code} from a client goes to every player, the sender included, and once more to the sender with
    /// origin 0 (0x4CBD9D falls through into 0x00A's block).
    /// </summary>
    private void OnClientError(Player player, GameMessage message)
    {
        var code = BinaryPrimitives.ReadUInt32LittleEndian(message.Body);
        Multicast(MessageType.Error, BitConverter.GetBytes(code), OriginOf(player, message), _ => true);
        SendError(player, code);
    }

    /// <summary>0x01A / 0x019: the host locks / unlocks the session; everyone hears it (0x4CA3D9, 0x4CA469).</summary>
    private void OnLock(Player player, GameMessage message)
    {
        if (!player.IsHost)
        {
            SendError(player, NotAllowedError);
            return;
        }
        Locked = message.Type == 0x01A;
        Log.Info(Locked ? $"Session is locked (requested by #{player.Slot})" : $"Session is unlocked (requested by #{player.Slot})");
        Multicast(message.Type, message.Body, 0, _ => true);
        Changed?.Invoke();
    }

    /// <summary>
    /// 0x01D: the host of a campaign or underworld session that hasn't entered the world marks it as a savegame;
    /// everyone gets the new flags in 0x01E {u32 flags} (0x4CAD99).
    /// </summary>
    private void OnSavegameFlag(Player player)
    {
        if (!player.IsHost || player.State == PlayerState.InGame ||
            (_options.Flags & (ServerFlags.Campaign | ServerFlags.Underworld)) == 0)
        {
            SendError(player, NotAllowedError);
            return;
        }
        _savegame = true;
        Log.Info("Savegame flag set by host");
        Multicast(0x01E, BitConverter.GetBytes((uint)Flags), 0, _ => true);
        Changed?.Invoke();
    }

    /// <summary>0x021 {u32 data flow}: shown in the player list, values above 2 become 0 (0x4CAE40).</summary>
    private void OnDataFlow(Player player, ReadOnlySpan<byte> body)
    {
        var flow = BinaryPrimitives.ReadUInt32LittleEndian(body);
        player.DataFlow = flow < 3 ? (byte)flow : (byte)0;
        SendPlayerList();
    }

    /// <summary>
    /// 0x01B, a 0x342-byte player list record (0x4D2EE0): the player's hero class, save slot, lobby id and hero
    /// summary change. A record with another version check kicks the player (reason 1), and so does a lobby id
    /// another player has (reason 2), which is only checked at a lobby, as on joining.
    /// </summary>
    private void OnPlayerRecord(Player player, ReadOnlySpan<byte> record)
    {
        if (record.Length != PlayerRecordSize)
        {
            return;
        }
        var version = BinaryPrimitives.ReadUInt16LittleEndian(record[0x10..]);
        if (version != _versionCheck)
        {
            Log.Info($"{player}: player record with version check {version}, server has {_versionCheck}");
            KickWithReason(player, 1);
            return;
        }
        var lobbyId = BinaryPrimitives.ReadInt32LittleEndian(record[0x12..]);
        if (AtLobby() && lobbyId != -1 && Players.Any(p => p != player && p.IsReady && p.LobbyId == lobbyId))
        {
            Log.Info($"{player}: lobby id {lobbyId} is already in the session");
            KickWithReason(player, 2);
            return;
        }
        player.HeroClass = record[4];
        player.HeroSlot = record[5];
        player.LobbyId = lobbyId;
        player.Hero = record.Slice(0x116, FirstContact.HeroBytes).ToArray();
        SendPlayerList();
    }

    /// <summary>
    /// 0x135 pauses, 0x134 continues the session; the other players hear it, but only when it changes
    /// (0x4C47AB, 0x4C4830). Any player may ask.
    /// </summary>
    private void OnPause(Player player, GameMessage message)
    {
        var pause = message.Type == 0x135;
        if (pause == Paused)
        {
            return;
        }
        Paused = pause;
        if (pause)
        {
            _calendar.Pause();
        }
        else
        {
            _calendar.Resume();
        }
        Log.Info(pause ? $"Session paused (requested by #{player.Slot})" : $"Session continued (requested by #{player.Slot})");
        Multicast(message.Type, message.Body, OriginOf(player, message), p => p != player);
    }

    /// <summary>
    /// 0x15B {u8 slot}: the host hands over to that player, or with 0 to the first other one in the world
    /// (TransferHost 0x4CDC50): 0x00D to the new host, nothing to the old one.
    /// </summary>
    private void OnHostHandover(Player player, ReadOnlySpan<byte> body)
    {
        if (!player.IsHost)
        {
            SendError(player, NotAllowedError);
            return;
        }
        var slot = body[0];
        var next = slot == 0
            ? Players.FirstOrDefault(p => !p.IsHost && p.State == PlayerState.InGame)
            : slot <= 16 ? _slots[slot] : null;
        if (next is not { IsReady: true, IsHost: false })
        {
            Log.Info("TransferHost: no player for host transfer found");
            return;
        }
        player.IsHost = false;
        next.IsHost = true;
        Send(next, MessageType.YouAreHost, []);
        Log.Info($"Host change from #{player.Slot} to #{next.Slot}");
        Changed?.Invoke();
    }
}
