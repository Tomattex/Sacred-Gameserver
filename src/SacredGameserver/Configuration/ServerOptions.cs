using System.Net;
using SacredGameserver.Logging;
using SacredGameserver.Protocol;
using SacredGameserver.Protocol.Lobby;

namespace SacredGameserver.Configuration;

public enum GameMode
{
    FreeGame,
    PlayerKiller,
    Campaign,
    CampaignUnderworld,
}

public enum SessionLevel
{
    Bronze,
    Silver,
    Gold,
    Platinum,
    Niobium,
}

/// <summary>How the server checks the data-file checksums players report in their first contact.</summary>
public enum DataCheckMode
{
    /// <summary>Compare with the checksums of the files in <see cref="ServerOptions.GameDirectory"/>.</summary>
    GameFiles,

    /// <summary>The first player to join defines the reference; later players must match it.</summary>
    FirstPlayer,

    /// <summary>Accept any data files.</summary>
    Off,
}

/// <summary>What the server does about items that can't be what they say (needs <see cref="ServerOptions.GameDirectory"/>).</summary>
public enum ItemCheckMode
{
    Off,

    /// <summary>Write them to the log.</summary>
    Log,

    /// <summary>As the original: correct what can be, refuse the rest.</summary>
    Repair,
}

public sealed class ServerOptions
{
    public string SessionName { get; set; } = "Sacred Gameserver";
    public string Password { get; set; } = "";
    public int MaxPlayers { get; set; } = 16;
    public GameMode Mode { get; set; } = GameMode.FreeGame;
    public SessionLevel Level { get; set; } = SessionLevel.Bronze;

    /// <summary>TCP port players connect to (NETWORK_PORT_TCP).</summary>
    public int TcpPort { get; set; } = 2006;

    /// <summary>UDP port of the LAN game list (NETWORK_PORT_LISTEN). 0 disables the LAN announcement.</summary>
    public int LanPort { get; set; } = 2005;

    public IPAddress BindAddress { get; set; } = IPAddress.Any;

    /// <summary>Address announced to players (NETWORK_IP_ADDRESS). Null: the first non-loopback IPv4 address.</summary>
    public IPAddress? PublicAddress { get; set; }

    /// <summary>Register at a lobby server (NETWORK_INTERNET).</summary>
    public bool Internet { get; set; }
    public string LobbyHost { get; set; } = "";
    public int LobbyPort { get; set; } = 7066;

    /// <summary>Lobby channel the session is listed in; 5 is "Open Net", where the original registers.</summary>
    public int LobbyChannel { get; set; } = ServerInfo.OpenNetChannel;

    /// <summary>
    /// Closed Net: the players' characters come from the lobby. Not in the original, which only loads a character
    /// the lobby sends unasked.
    /// </summary>
    public bool ClosedNet { get; set; }

    /// <summary>
    /// Closed Net: every character loaded from and saved to the lobby is also written here as a .pax, so a bad save
    /// can be undone. Null: none kept.
    /// </summary>
    public string? CharacterBackups { get; set; } = "characters";

    /// <summary>The game version clients must have, as a number (2028 is 2.28).</summary>
    public int GameVersion { get; set; } = ProtocolVersion.SacredGold;

    /// <summary>Player info shown in the session (NETWORK_PLAYERDATA): 0 none, 1 standard, 2 extended.</summary>
    public int PlayerData { get; set; } = 1;

    /// <summary>The Sacred installation, for the data-file checksums and the item check. Optional.</summary>
    public string? GameDirectory { get; set; }
    public DataCheckMode DataCheck { get; set; } = DataCheckMode.FirstPlayer;

    public ItemCheckMode ItemCheck { get; set; } = ItemCheckMode.Log;

    /// <summary>Skip the cheat checks: players may join with any hero and send any item data.</summary>
    public bool Insecure { get; set; }

    public TimeSpan FirstContactTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public string? LogFile { get; set; } = "gameserver.log";
    public LogLevel LogLevel { get; set; } = LogLevel.Info;

    /// <summary>Log every game message (type, sender, size).</summary>
    public bool TraceMessages { get; set; }

    /// <summary>Record every game message, in full, as JSON lines to this file.</summary>
    public string? CapturePath { get; set; }

    /// <summary>Unix socket for operator commands (sacred-gameserver ctl). Null: none.</summary>
    public string? ControlPath { get; set; }

    public ServerFlags Flags
    {
        get
        {
            var flags = ServerFlags.Dedicated | ServerFlags.Preconfigured;
            if (Password.Length > 0)
            {
                flags |= ServerFlags.HasPassword;
            }
            flags |= Mode switch
            {
                GameMode.PlayerKiller => ServerFlags.PlayerKiller,
                GameMode.Campaign => ServerFlags.Campaign,
                GameMode.CampaignUnderworld => ServerFlags.Campaign | ServerFlags.Underworld,
                _ => ServerFlags.FreeGame,
            };
            flags |= Level switch
            {
                SessionLevel.Silver => ServerFlags.Silver,
                SessionLevel.Gold => ServerFlags.Gold,
                SessionLevel.Platinum => ServerFlags.Platinum,
                SessionLevel.Niobium => ServerFlags.Niobium,
                _ => ServerFlags.None,
            };
            return flags;
        }
    }

    public IEnumerable<string> Validate()
    {
        if (MaxPlayers is < 1 or > 16)
        {
            yield return "max players must be between 1 and 16";
        }
        if (TcpPort is < 1 or > 65535)
        {
            yield return "tcp port out of range";
        }
        if (LanPort is < 0 or > 65535)
        {
            yield return "lan port out of range";
        }
        if (Internet && string.IsNullOrWhiteSpace(LobbyHost))
        {
            yield return "internet mode needs a lobby host";
        }
        if (ClosedNet && !Internet)
        {
            yield return "closed net needs a lobby (internet mode)";
        }
        if (DataCheck == DataCheckMode.GameFiles && string.IsNullOrWhiteSpace(GameDirectory))
        {
            yield return "data check 'files' needs a game directory";
        }
        if (ItemCheck == ItemCheckMode.Repair && string.IsNullOrWhiteSpace(GameDirectory))
        {
            yield return "item check 'repair' needs a game directory";
        }
        if (SessionName.Length is 0 or > 79)
        {
            yield return "session name must have 1 to 79 characters";
        }
    }
}
