using System.Buffers.Binary;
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

    /// <summary>0x009 code the client shows as "the character savegame can't be used".</summary>
    private const uint CharacterUnusableError = 0x6C;

    /// <summary>How long a Closed Net player may wait for its character.</summary>
    private static readonly TimeSpan CharacterTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How often the characters of Closed Net players in the world are stored at the lobby.</summary>
    private static readonly TimeSpan CharacterSaveInterval = TimeSpan.FromMinutes(5);

    private long _nextCharacterSave = (long)CharacterSaveInterval.TotalMilliseconds;

    /// <summary>Whether the session is hardcore: the host's hero decides.</summary>
    private bool _hardcore;

    /// <summary>
    /// Closed Net: the player's character comes from the lobby, asked for by lobby id and hero save slot. The client
    /// waits for it (UI_BUSY_WAIT4SERVER) with no timeout of its own, so a player without one is told and dropped.
    /// </summary>
    private void AwaitCharacter(Player player)
    {
        if (player.LobbyId <= 0 || player.HeroSlot is < 1 or > 8 || !AtLobby())
        {
            DropWithoutCharacter(player, "no lobby character to load");
            return;
        }
        player.AwaitingCharacterSince = Ticks;
    }

    private void DropWithoutCharacter(Player player, string reason)
    {
        Log.Info($"{player}: {reason}");
        Span<byte> error = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(error, CharacterUnusableError);
        Send(player, MessageType.Error, error);
        RemovePlayer(player, reason, notifyConnection: true);
    }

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
        player.AwaitingCharacterSince = 0;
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
        if (_options.ClosedNet)
        {
            player.Character = CharacterSave.FromLobby(data, player.Slot);
            if (player.Character is not null)
            {
                Backup(player, player.Character.LoadedFile, "loaded");
            }
            else
            {
                Log.Warning($"{player}'s savegame has a layout this server can't write back: its progress won't be saved");
                SendSystemChat(player, "This server can't save your character: your progress in this game will be lost.");
            }
        }
    }

    /// <summary>Stores a Closed Net player's character at the lobby, as it is now.</summary>
    private void SaveCharacter(Player player)
    {
        if (player.Character is not { } character)
        {
            return;
        }
        try
        {
            var data = character.ToLobbyData(_world.LatestData);
            Log.Info($"Saving {player}'s character: level {character.Hero.Level}, {data.Length} bytes");
            Backup(player, character.SavedFile!, "saved");
            CharacterSaved?.Invoke(player, data);
        }
        catch (Exception ex)
        {
            Log.Error($"Could not save {player}'s character", ex);
        }
    }

    /// <summary>Stores the character of every Closed Net player in the world; returns how many.</summary>
    public int SaveCharacters()
    {
        var players = Players.Where(p => p.State == PlayerState.InGame && p.Character is not null).ToList();
        foreach (var p in players)
        {
            SaveCharacter(p);
        }
        return players.Count;
    }

    /// <summary>Keeps a copy of a character's savegame (--character-backups).</summary>
    private void Backup(Player player, byte[] file, string what)
    {
        if (_options.CharacterBackups is not { } folder)
        {
            return;
        }
        try
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"{player.LobbyId}-{player.HeroSlot}-{DateTime.Now:yyyyMMdd-HHmmss}-{what}.pax");
            File.WriteAllBytes(path, file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Could not keep a copy of {player}'s character: {ex.Message}");
        }
    }

    private void CheckCharacters(long now)
    {
        foreach (var p in Players.Where(p => p.AwaitingCharacterSince != 0 && now - p.AwaitingCharacterSince > CharacterTimeout.TotalMilliseconds).ToList())
        {
            DropWithoutCharacter(p, "the lobby sent no character");
        }
        if (now >= _nextCharacterSave)
        {
            _nextCharacterSave = now + (long)CharacterSaveInterval.TotalMilliseconds;
            SaveCharacters();
        }
    }
}
