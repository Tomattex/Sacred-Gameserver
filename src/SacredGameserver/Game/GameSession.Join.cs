using System.Buffers.Binary;
using System.Text;
using SacredGameserver.Logging;
using SacredGameserver.Protocol.Game;

namespace SacredGameserver.Game;

public sealed partial class GameSession
{
    // Welcome flags (0x4EB8E9..0x4EBDA3): 0x01 host, 0x02 session starting, 0x04 the session is running
    // (the host is in the world), 0x08 the server is registered at a lobby.
    private const byte WelcomeHost = 0x01;
    private const byte WelcomeStarting = 0x02;
    private const byte WelcomeRunning = 0x04;
    private const byte WelcomeLobby = 0x08;

    private const int HostRefs = 3000;

    // Player list record (0x4D3030): 17 records of 834 bytes, record 0 describes the session.
    private const int ListRecordSize = 834;
    private const int ListSize = ListRecordSize * 17;

    /// <summary>
    /// Only the player in this slot becomes host on joining (0x4EBC0F): a client runs the scripts that fill a new
    /// world, its chests, characters and quests, only in slot 1.
    /// </summary>
    private const int HostSlot = 1;

    /// <summary>Kick reason of the players left without a host.</summary>
    private const int HostLeftReason = 0x10;

    private byte[] _lastPlayerList = [];

    private void OnFirstContact(Player player, GameMessage message)
    {
        if (player.State != PlayerState.Connected)
        {
            Log.Warning($"{player}: second first contact ignored");
            return;
        }
        if (!FirstContact.TryParse(message.Body, out var contact))
        {
            Log.Warning($"{player}: first contact of {message.Body.Length} bytes is too short");
            Refuse(player, RefuseReason.Version, 0);
            return;
        }

        Log.Info($"FIRSTCONTACT from #{player.Slot}: '{contact.Name}', lobby id {contact.LobbyId}, version {contact.VersionCheck}");

        if (contact.VersionCheck != _versionCheck)
        {
            Log.Info($"{player} refused: version check {contact.VersionCheck}, server has {_versionCheck}");
            Refuse(player, RefuseReason.Version, 0);
            return;
        }
        // Only checked while registered at a lobby (0x4EB45F): on a LAN every client sends lobby id 0.
        if (AtLobby() && contact.LobbyId != -1 && Players.Any(p => p != player && p.IsReady && p.LobbyId == contact.LobbyId))
        {
            Log.Info($"{player} refused: lobby id {contact.LobbyId} is already in the session");
            Refuse(player, RefuseReason.LobbyIdInUse, 0);
            return;
        }
        if (!MeetsLevelRequirements(contact))
        {
            Log.Info($"{player} refused: level {contact.HeroLevel} does not match the level requirements" +
                (contact.Hardcore && contact.HeroDied ? " (a dead hardcore hero)" : ""));
            Refuse(player, RefuseReason.LevelRequirements, 0);
            return;
        }
        var mismatch = _checksums.Check(contact);
        if (mismatch != 0)
        {
            Log.Info($"{player} refused: data files differ (mask 0x{mismatch:X})");
            Refuse(player, RefuseReason.DataFiles, mismatch);
            return;
        }
        _checksums.Learn(contact);

        player.Name = contact.Name;
        player.LobbyId = contact.LobbyId;
        player.DataFlow = contact.DataFlow;
        player.HeroClass = contact.HeroClass;
        player.HeroSlot = contact.HeroSlot;
        player.Hero = contact.Hero.ToArray();
        player.Contact = contact;
        player.State = PlayerState.Approved;
        player.PasswordAccepted = Password.Length == 0;
        PlayerCount++;

        byte flags = 0;
        if (player.Slot == HostSlot && !Running && !Players.Any(p => p.IsHost && p.IsReady))
        {
            player.IsHost = true;
            // The host's hero decides whether the session is hardcore (0x4EBD5D).
            _hardcore = contact.Hardcore;
            flags |= WelcomeHost;
            Log.Info($"{player} is host");
        }
        if (Running)
        {
            flags |= WelcomeRunning;
        }
        else if (Starting)
        {
            flags |= WelcomeStarting;
        }
        if (AtLobby())
        {
            // Set whenever the server is registered at a lobby (0x4EB927); the client then treats the session as
            // one of the lobby's.
            flags |= WelcomeLobby;
        }
        Span<byte> welcome = stackalloc byte[6];
        welcome[0] = flags;
        welcome[1] = (byte)player.Slot;
        Send(player, MessageType.Welcome, welcome);
        Log.Info($"Player {player} approved");

        // The original queues it from its network thread (0x4EC10E), so it lands anywhere among the next few.
        SendCalendar(player);
        if (player.PasswordAccepted)
        {
            SendPlayerList();
        }
        // The others learn of the new player from an empty 0x151 in its name (recorded from the original).
        Broadcast(MessageType.PlayerJoined, [], player.Slot);
        StartTimeSync(player);
        if (player.IsHost)
        {
            // Observed on the original: the host gets refs to build the world right away (0x4EBFE7).
            GrantRefs(player, HostRefs);
        }
        else if (Running)
        {
            // Joining a running session: refs to create objects right away (0x4EC087).
            GrantRefs(player, JoinerRefs);
        }
        if (_options.ClosedNet)
        {
            AwaitCharacter(player);
        }
        PlayerJoined?.Invoke(player);
        Changed?.Invoke();
    }

    private void Refuse(Player player, RefuseReason reason, uint mismatch)
    {
        Span<byte> body = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(body, (uint)reason);
        BinaryPrimitives.WriteUInt32LittleEndian(body[4..], mismatch);
        Send(player, MessageType.Refused, body, origin: 0);
        RemovePlayer(player, $"refused ({reason})", notifyConnection: true);
    }

    /// <summary>
    /// 0x012 (0x4CA22E): the session password, or a new one from the host of a session without one.
    /// Answers 0x014 (accepted) or 0x013 (wrong); a player guessing too often is kicked.
    /// </summary>
    private void OnPassword(Player player, GameMessage message)
    {
        var text = ReadUtf16(message.Body);
        if (text.Length == 0)
        {
            Log.Warning($"Empty password received from {player}");
            return;
        }
        if (Password.Length > 0)
        {
            if (string.Equals(text, Password, StringComparison.OrdinalIgnoreCase))
            {
                player.PasswordAccepted = true;
                player.PasswordTries = 0;
                Send(player, MessageType.PasswordAccepted, []);
                SendPlayerList();
                Log.Info($"{player} has sent the correct password");
                return;
            }
            player.PasswordTries++;
            Send(player, MessageType.PasswordWrong, []);
            Log.Info($"{player} has sent the wrong password");
            if (player.PasswordTries >= MaxPasswordTries)
            {
                Kick(player.Slot, "too many wrong passwords");
            }
            return;
        }
        if (player.IsHost && player.State == PlayerState.Approved)
        {
            Password = text;
            player.PasswordAccepted = true;
            Send(player, MessageType.PasswordAccepted, []);
            SendPlayerList();
            Log.Info($"{player} has set a new password");
            Changed?.Invoke();
        }
    }

    private const int MaxPasswordTries = 5;

    /// <summary>
    /// 0x01B to everyone who passed the password (0x4D3030), when it changed; <paramref name="leaver"/>, a player
    /// that has left the game but is still connected, gets it as well.
    /// </summary>
    private void SendPlayerList(Player? leaver = null)
    {
        var list = BuildPlayerList();
        if (list.AsSpan().SequenceEqual(_lastPlayerList))
        {
            return;
        }
        _lastPlayerList = list;
        foreach (var p in Players)
        {
            if ((p.IsReady || p == leaver) && p.PasswordAccepted)
            {
                Send(p, MessageType.PlayerList, list);
            }
        }
    }

    private byte[] BuildPlayerList()
    {
        var list = new byte[ListSize];
        var session = list.AsSpan(0, ListRecordSize);
        if (PublicAddress is not null)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(session,
                BinaryPrimitives.ReadUInt32BigEndian(PublicAddress.MapToIPv4().GetAddressBytes()));
        }
        WriteUtf16(session.Slice(0x16, 256), _options.SessionName);

        for (var slot = 1; slot <= 16; slot++)
        {
            if (_slots[slot] is not { State: not PlayerState.Connected } p)
            {
                continue;
            }
            var r = list.AsSpan(slot * ListRecordSize, ListRecordSize);
            BinaryPrimitives.WriteUInt32LittleEndian(r,
                BinaryPrimitives.ReadUInt32BigEndian(p.EndPoint.Address.MapToIPv4().GetAddressBytes()));
            // The hero object's type if there is one, else the first contact's class (0x4D3215).
            var heroClass = (byte)(_world.TypeOf(slot) ?? p.HeroClass);
            r[0x04] = heroClass == 7 ? (byte)6 : heroClass;
            r[0x05] = p.HeroSlot;
            r[0x06] = (byte)(p.HeroInWorld && p.State != PlayerState.Leaving ? 1 : 0);
            r[0x07] = (byte)(p.IsHost ? 1 : 0);
            BinaryPrimitives.WriteUInt32LittleEndian(r[0x0C..], p.DataFlow);
            BinaryPrimitives.WriteInt32LittleEndian(r[0x12..], p.LobbyId);
            WriteUtf16(r.Slice(0x16, 256), p.Name);
            p.Hero.AsSpan(0, Math.Min(p.Hero.Length, FirstContact.HeroBytes)).CopyTo(r[0x116..]);
        }
        return list;
    }

    /// <summary>
    /// The host left (0x4D6B2A). The first other player in the world takes over (TransferHost 0x4CDC50): 0x00D to it.
    /// With nobody there the session is over, and those still in the room or loading are thrown out: none of them
    /// could build the world (see <see cref="HostSlot"/>).
    /// </summary>
    private void ReplaceHost()
    {
        var next = Players.FirstOrDefault(p => p.State == PlayerState.InGame);
        if (next is null)
        {
            if (Players.Any(p => p.IsReady))
            {
                Log.Info("No player in the world to take over as host: the session is over");
                CloseRoom();
            }
            return;
        }
        next.IsHost = true;
        Send(next, MessageType.YouAreHost, []);
        Log.Info($"Host changed to {next}");
    }

    private bool _closingRoom;

    /// <summary>Throws out everyone; the caller starts the session over.</summary>
    private void CloseRoom()
    {
        _closingRoom = true;
        foreach (var p in Players.Where(p => p.IsReady).ToList())
        {
            KickWithReason(p, HostLeftReason);
        }
        _closingRoom = false;
    }

    private static string ReadUtf16(ReadOnlySpan<byte> data)
    {
        var chars = 0;
        while ((chars + 1) * 2 <= data.Length && BinaryPrimitives.ReadUInt16LittleEndian(data[(chars * 2)..]) != 0)
        {
            chars++;
        }
        return Encoding.Unicode.GetString(data[..(chars * 2)]);
    }

    private static void WriteUtf16(Span<byte> field, string text)
    {
        var max = field.Length / 2 - 1;
        Encoding.Unicode.GetBytes(text.Length > max ? text[..max] : text, field);
    }
}
