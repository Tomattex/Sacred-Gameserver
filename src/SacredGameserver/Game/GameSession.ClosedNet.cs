using SacredGameserver.Logging;
using SacredGameserver.Protocol.Game;

namespace SacredGameserver.Game;

public sealed partial class GameSession
{
    // The lobby's character data: u8 preview[556] (the hero summary of the savegame), i32 zlib length, then the
    // savegame as u32 plain length and zlib.
    private const int PreviewSize = FirstContact.HeroBytes;
    private const int PreviewHardcore = 0xF3;

    /// <summary>Kick reason of a character that doesn't meet the session's requirements (0x4CB53C).</summary>
    private const int LevelRequirementsReason = 3;

    /// <summary>Whether the session is hardcore: the host's hero decides.</summary>
    private bool _hardcore;

    /// <summary>
    /// A character from the lobby (SendPublicData, queued by the original as internal 0x029 and handled at
    /// 0x4CB287) for the player with that lobby id whose hero is in that save slot. The host's character decides
    /// whether the session is hardcore; a player whose first contact doesn't meet the level requirement, isn't as
    /// hardcore as the session or is a dead hardcore hero is kicked (reason 3). Otherwise the player gets the data
    /// unchanged as 0x132; the client loads its hero from it.
    /// </summary>
    public void OnLobbyCharacter(int lobbyId, int block, byte[] data)
    {
        // Block 0 is the lobby's cheat counter, 10 the profile; a preview alone has no savegame.
        if (block is < 1 or > 8 || data.Length <= PreviewSize + 4)
        {
            Log.Debug($"Lobby data for lobby id {lobbyId}, block {block} ({data.Length} bytes) ignored");
            return;
        }
        var player = Players.FirstOrDefault(p => p.IsReady && p.LobbyId == lobbyId && p.HeroSlot == block);
        if (player?.Contact is not { } contact)
        {
            Log.Info($"Character from the lobby for lobby id {lobbyId}, block {block}: no such player");
            return;
        }
        if (player.IsHost)
        {
            _hardcore = data[PreviewHardcore] != 0;
        }
        if (!_options.Insecure && (contact.HeroLevel == 0 || contact.Hardcore != _hardcore || !MeetsLevelRequirements(contact)))
        {
            Log.Info($"{player}'s character does not match the level requirements");
            KickWithReason(player, LevelRequirementsReason);
            return;
        }
        Send(player, MessageType.CharacterSavegame, data);
        Log.Info($"Character savegame from the lobby (lobby id {lobbyId}, block {block}, {data.Length} bytes) sent to {player}");
    }
}
