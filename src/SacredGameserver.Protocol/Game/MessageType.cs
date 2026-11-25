namespace SacredGameserver.Protocol.Game;

/// <summary>
/// Game message types as far as they are identified. Names follow the original's log texts where it has them.
/// Types the gameserver only handles internally (queued by its network thread) are marked as such.
/// </summary>
public static class MessageType
{
    public const ushort ChatPrivate = 0x003;
    public const ushort ChatTeam = 0x004;
    public const ushort ChatPublic = 0x005;

    /// <summary>Server to client: an error code (u32) answering a request the player may not make.</summary>
    public const ushort Error = 0x009;

    /// <summary>Server to client: the world's date and time of day (508 bytes).</summary>
    public const ushort Calendar = 0x00B;

    /// <summary>Broadcast after 0x040: session settings, 32 bytes.</summary>
    public const ushort SessionSettings = 0x00C;

    /// <summary>Server to client, empty: the player is the host now (TransferHost 0x4CDC50).</summary>
    public const ushort YouAreHost = 0x00D;

    /// <summary>Server to client, empty: the player is no longer the host.</summary>
    public const ushort NoLongerHost = 0x00E;

    /// <summary>Client to server, empty: the player's hero is in the world.</summary>
    public const ushort HeroInWorld = 0x00F;

    /// <summary>Client to server, the first message on a connection: version, lobby id, data checksums, hero.</summary>
    public const ushort FirstContact = 0x010;

    /// <summary>Server to client, answers <see cref="FirstContact"/>: flags and the player's slot.</summary>
    public const ushort Welcome = 0x011;

    /// <summary>Client to server: the session password (UTF-16).</summary>
    public const ushort Password = 0x012;

    /// <summary>Server to client, empty: wrong password.</summary>
    public const ushort PasswordWrong = 0x013;

    /// <summary>Server to client, empty: password accepted.</summary>
    public const ushort PasswordAccepted = 0x014;

    /// <summary>Server to client: the state of all 16 player slots (0x3762 bytes).</summary>
    public const ushort PlayerList = 0x01B;

    /// <summary>Client to server, {u32 reason}: leave the game; the server closes the connection.</summary>
    public const ushort LeaveAndClose = 0x01C;

    /// <summary>
    /// Server to client, empty: the player simulated the sector it came from and walked into one that someone else
    /// simulates.
    /// </summary>
    public const ushort SectorMasterLost = 0x01F;

    /// <summary>Server to client, empty: the player simulates the sector it is in (nobody did).</summary>
    public const ushort SectorMaster = 0x020;

    public const ushort ChatLong = 0x032;

    /// <summary>Forwarded to the player whose lobby id is the body's first dword.</summary>
    public const ushort LobbyForwardA = 0x035;
    public const ushort LobbyForwardB = 0x036;

    /// <summary>Server to client after a refused first contact: u32 reason, u32 mismatching data files.</summary>
    public const ushort Refused = 0x03F;

    /// <summary>Internal: the player was approved, start the time sync.</summary>
    public const ushort InternalStartTimeSync = 0x041;

    /// <summary>Internal: measure the TinCat round trip.</summary>
    public const ushort InternalPing = 0x042;

    /// <summary>Time sync request: {u32, u32 sender time, u32 now, u32 last round trip} from the server.</summary>
    public const ushort TimeSync = 0x043;

    /// <summary>Time sync answer: {u32, u32 echoed time, u32 sender time}.</summary>
    public const ushort TimeSyncReply = 0x044;

    public const ushort InternalPingResult = 0x045;

    /// <summary>Internal: send the player list to a newly approved player.</summary>
    public const ushort InternalApproved = 0x101;

    /// <summary>Internal: a connection was closed.</summary>
    public const ushort InternalConnectionLost = 0x109;

    /// <summary>
    /// Client to server, 62 bytes: the sectors the player's view entered and left; echoed with the server's part
    /// filled in.
    /// </summary>
    public const ushort SectorChange = 0x148;

    /// <summary>
    /// {u32 reason} in the leaving player's name: 8 kicked, 9 connection lost. A client sends it to leave the game
    /// and waits for its own 0x150 back.
    /// </summary>
    public const ushort PlayerLeft = 0x150;

    /// <summary>Server to client, empty, origin the new player: a player joined.</summary>
    public const ushort PlayerJoined = 0x151;

    /// <summary>Client: {u32 count} asks for object refs; server: {u32 refs[]} hands them out.</summary>
    public const ushort RequestRefs = 0x153;

    /// <summary>Client: {u32 lowest, u32 count} asks for trigger ids; server: {u32 first, u32 count}.</summary>
    public const ushort RequestTriggers = 0x154;

    /// <summary>Client: {u32 refs[]} it uses already (a savegame's objects).</summary>
    public const ushort ClaimRefs = 0x155;

    /// <summary>Client to server, {u32 ref}: the player dropped the object (e.g. it unloaded the object's sector).</summary>
    public const ushort ObjectUnloaded = 0x168;

    /// <summary>
    /// Server to client: the player's character from the lobby (Closed Net), u8 preview[556], i32 zlib length, u32
    /// plain length, zlib.
    /// </summary>
    public const ushort CharacterSavegame = 0x132;

    /// <summary>Client to server, {u32 ref, u32, u32 area}: a creature was killed.</summary>
    public const ushort Kill = 0x17D;

    /// <summary>Server to client, {u32 monsters left, u32 region}: a region's kill counter.</summary>
    public const ushort RegionKills = 0x17E;

    /// <summary>Client to server, empty: send me the world's state (0x1B2, 0x1B4, 0x1B3, 0x1B1).</summary>
    public const ushort WorldStateRequest = 0x1B5;

    /// <summary>Server to client: {u32 ref, u32 owner slot}, the player that simulates the object now.</summary>
    public const ushort ObjectOwner = 0x171;
    public const ushort KickQuietly = 0x156;
    public const ushort Kick = 0x157;

    public static string Name(ushort type) => type switch
    {
        ChatPrivate => "CHAT_PRIVATE",
        ChatTeam => "CHAT_TEAM",
        ChatPublic => "CHAT_PUBLIC",
        Error => "ERROR",
        Calendar => "CALENDAR",
        SessionSettings => "SESSION_SETTINGS",
        FirstContact => "FIRSTCONTACT",
        Welcome => "WELCOME",
        Password => "PASSWORD",
        HeroInWorld => "HERO_IN_WORLD",
        PlayerList => "PLAYER_LIST",
        LeaveAndClose => "LEAVE_AND_CLOSE",
        SectorMasterLost => "SECTOR_MASTER_LOST",
        SectorMaster => "SECTOR_MASTER",
        SectorChange => "SECTOR_CHANGE",
        ChatLong => "CHAT_LONG",
        LobbyForwardA or LobbyForwardB => "LOBBY_FORWARD",
        Refused => "REFUSED",
        TimeSync => "TIMESYNC",
        TimeSyncReply => "TIMESYNC_REPLY",
        PlayerLeft => "PLAYER_LEFT",
        PlayerJoined => "PLAYER_JOINED",
        RequestRefs => "REQUEST_REFS",
        RequestTriggers => "REQUEST_TRIGGERS",
        ClaimRefs => "CLAIM_REFS",
        ObjectUnloaded => "OBJECT_UNLOADED",
        CharacterSavegame => "CHARACTER_SAVEGAME",
        Kill => "KILL",
        RegionKills => "REGION_KILLS",
        WorldStateRequest => "WORLD_STATE_REQUEST",
        KickQuietly => "KICK_QUIETLY",
        Kick => "KICK",
        _ => $"0x{type:X3}",
    };
}
