using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Threading.Channels;
using SacredGameserver.Configuration;
using SacredGameserver.Logging;
using SacredGameserver.Network;
using SacredGameserver.Protocol;
using SacredGameserver.Protocol.Game;
using SacredGameserver.Protocol.TinCat;

namespace SacredGameserver.Game;

/// <summary>
/// The game session: player slots and everything the server keeps about the world. All of it runs on one task that
/// consumes the network events in order, so no game state needs locking.
/// </summary>
public sealed partial class GameSession
{
    /// <summary>Messages are flushed in blocks below this size (the original's CAS buffer limit, 0x4EAB70).</summary>
    private const int MaxBlockBytes = 0xFFA0;

    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan LoadingTimeout = TimeSpan.FromMinutes(4);
    private static readonly TimeSpan SilenceTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan IdleWarning = TimeSpan.FromMinutes(14);
    private static readonly TimeSpan IdleKick = TimeSpan.FromMinutes(15);

    /// <summary>A client that left the game closes its connection; this is how long it gets.</summary>
    private static readonly TimeSpan LeavingTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Measured on the original: players in the world get the calendar every 30 s.</summary>
    private static readonly TimeSpan CalendarInterval = TimeSpan.FromSeconds(30);

    private long _nextCalendar = (long)CalendarInterval.TotalMilliseconds;

    /// <summary>Moved heroes go to the players far from them once a second (0x4DC478).</summary>
    private static readonly TimeSpan HeroUpdateInterval = TimeSpan.FromSeconds(1);

    /// <summary>How long (ms) a hero entering the world is protected.</summary>
    private const int EntryProtection = 10000;

    private long _nextHeroUpdate;

    private readonly ServerOptions _options;
    private readonly TinCatServer _net;
    private readonly DataChecksums _checksums;
    private readonly LevelBrackets _brackets;
    private readonly ItemCheck? _itemCheck;
    private readonly Player?[] _slots = new Player?[17];
    private readonly Dictionary<uint, Player> _byConnection = [];
    private ObjectRefs _refs = new();
    private readonly WorldCache _world = new();
    private readonly GameCalendar _calendar = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly ushort _versionCheck;
    private uint _lastTrigger;

    public GameSession(ServerOptions options, TinCatServer net, DataChecksums checksums)
    {
        _options = options;
        _net = net;
        _checksums = checksums;
        _brackets = LevelBrackets.Load(options.GameDirectory);
        if (options.ItemCheck != ItemCheckMode.Off && !options.Insecure && options.GameDirectory is { } game && ItemData.Load(game) is { } items)
        {
            _itemCheck = new ItemCheck(items);
        }
        _versionCheck = ProtocolVersion.Check(options.GameVersion);
        Password = options.Password;
    }

    /// <summary>Records every game message in and out (--capture).</summary>
    public Tools.MessageRecorder? Recorder { get; set; }

    /// <summary>Raised on the game task when players join, leave or the session settings change.</summary>
    public event Action? Changed;

    /// <summary>Raised on the game task when a player's first contact was accepted.</summary>
    public event Action<Player>? PlayerJoined;

    /// <summary>Raised on the game task when an accepted player left.</summary>
    public event Action<Player>? PlayerLeft;

    /// <summary>Raised on the game task with a Closed Net character to store at the lobby.</summary>
    public event Action<Player, byte[]>? CharacterSaved;

    public string Password { get; private set; }

    public int PlayerCount { get; private set; }

    public IPAddress? PublicAddress { get; set; }

    /// <summary>Whether the server is registered at a lobby; read on the game task.</summary>
    public Func<bool> AtLobby { get; set; } = () => false;

    /// <summary>Server time in milliseconds, the time base of the time sync messages.</summary>
    private uint Now => (uint)_clock.ElapsedMilliseconds;

    private long Ticks => _clock.ElapsedMilliseconds;

    public IEnumerable<Player> Players => _slots.OfType<Player>();

    public async Task RunAsync(ChannelReader<NetEvent> events, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TickInterval);
        var tick = timer.WaitForNextTickAsync(token).AsTask();
        Task<bool>? read = null;
        while (!token.IsCancellationRequested)
        {
            read ??= events.WaitToReadAsync(token).AsTask();
            try
            {
                await Task.WhenAny(read, tick).ConfigureAwait(false);
                if (read.IsCompleted)
                {
                    if (!await read.ConfigureAwait(false))
                    {
                        break;
                    }
                    read = null;
                }
                if (tick.IsCompleted)
                {
                    await tick.ConfigureAwait(false);
                    CheckTimeouts();
                    tick = timer.WaitForNextTickAsync(token).AsTask();
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            while (events.TryRead(out var e))
            {
                try
                {
                    Handle(e);
                }
                catch (Exception ex)
                {
                    Log.Error($"Error handling {e.GetType().Name} from connection #{e.ConnectionId}", ex);
                }
            }
            FlushAll();
        }
    }

    private void Handle(NetEvent e)
    {
        switch (e)
        {
            case ConnectionOpened opened:
                OnConnected(opened);
                break;
            case ConnectionClosed closed:
                if (_byConnection.TryGetValue(closed.ConnectionId, out var leaving))
                {
                    Recorder?.Record(leaving.Slot, "close", new { reason = closed.Reason });
                    RemovePlayer(leaving, closed.Reason, notifyConnection: false);
                }
                break;
            case DataReceived data:
                OnData(data);
                break;
            case Command command:
                command.Action();
                break;
        }
    }

    private void OnConnected(ConnectionOpened e)
    {
        var slot = FreeSlot();
        if (slot == 0 || Locked)
        {
            var reason = Locked ? "session locked" : "session full";
            Log.Info($"{e.RemoteEndPoint} refused: {reason}");
            _net.Disconnect(e.ConnectionId, reason);
            return;
        }
        var player = new Player(slot, e.ConnectionId, e.RemoteEndPoint, Ticks);
        _slots[slot] = player;
        _byConnection[e.ConnectionId] = player;
        Log.Info($"Player #{slot} connected from {e.RemoteEndPoint}");
    }

    private int FreeSlot()
    {
        var limit = Math.Clamp(_options.MaxPlayers, 1, 16);
        for (var slot = 1; slot <= limit; slot++)
        {
            if (_slots[slot] is null)
            {
                return slot;
            }
        }
        return 0;
    }

    private void OnData(DataReceived e)
    {
        if (!_byConnection.TryGetValue(e.ConnectionId, out var player))
        {
            return;
        }
        if (e.Module != CustomData.GameModule)
        {
            Log.Debug($"{player}: data for module {e.Module} ignored");
            return;
        }
        if (!MessagePacking.TryUnpack(e.Data.Span, out var block, out var error))
        {
            Log.Warning($"{player}: bad message block ({error}), disconnecting");
            RemovePlayer(player, "corrupt data", notifyConnection: true);
            return;
        }
        player.LastReceive = Ticks;
        foreach (var message in GameMessage.Split(block))
        {
            if (_slots[player.Slot] != player)
            {
                return;
            }
            OnMessage(player, message);
        }
    }

    private void OnMessage(Player player, GameMessage message)
    {
        Recorder?.Message(player.Slot, "in", message);
        if (_options.TraceMessages)
        {
            Log.Info($"<- {player} {MessageType.Name(message.Type)} {message.Length - GameMessage.HeaderSize}b seq {message.Sequence}");
        }

        if (message.Type == MessageType.FirstContact)
        {
            OnFirstContact(player, message);
            return;
        }
        if (player.State == PlayerState.Connected)
        {
            Log.Debug($"{player}: {MessageType.Name(message.Type)} before first contact ignored");
            return;
        }
        if (player.State == PlayerState.Leaving)
        {
            return;
        }
        if (message.Sender != player.Slot || !message.ChecksumValid)
        {
            Log.Warning($"{player}: {MessageType.Name(message.Type)} with sender #{message.Sender} or a bad checksum ignored");
            return;
        }
        if (message.Sequence > player.LastInSequence)
        {
            var expected = (ushort)(player.LastInSequence + 1);
            player.LastInSequence = expected;
            if (message.Sequence != expected)
            {
                Log.Debug($"{player}: message id {message.Sequence}, expected {expected}");
            }
        }
        Dispatch(player, message);
    }

    /// <summary>Queues a message for a player; it goes out with the next flush.</summary>
    private void Send(Player player, byte[] message)
    {
        Recorder?.Message(player.Slot, "out", new GameMessage(message));
        if (_options.TraceMessages)
        {
            var m = new GameMessage(message);
            Log.Info($"-> {player} {MessageType.Name(m.Type)} {m.Length - GameMessage.HeaderSize}b");
        }
        if (player.OutboxBytes + message.Length > MaxBlockBytes)
        {
            Flush(player);
        }
        player.Outbox.Add(message);
        player.OutboxBytes += message.Length;
    }

    /// <summary>Messages the server addresses to one player carry origin 0, as the original's do.</summary>
    private void Send(Player player, ushort type, ReadOnlySpan<byte> body, int origin = 0) =>
        Send(player, GameMessage.Create(type, body, origin));

    /// <summary>Sends to every player that passes <paramref name="filter"/>, except the origin.</summary>
    private void Broadcast(ushort type, ReadOnlySpan<byte> body, int origin, Func<Player, bool>? filter = null) =>
        Multicast(type, body, origin, p => p.Slot != origin && (filter is null || filter(p)));

    /// <summary>Sends to every player that passes <paramref name="filter"/>, the origin's player included.</summary>
    private void Multicast(ushort type, ReadOnlySpan<byte> body, int origin, Func<Player, bool> filter, bool toLeaving = false)
    {
        var message = GameMessage.Create(type, body, origin);
        foreach (var p in Players)
        {
            if ((p.IsReady || toLeaving && p.State == PlayerState.Leaving) && filter(p))
            {
                Send(p, (byte[])message.Clone());
            }
        }
    }

    private void FlushAll()
    {
        foreach (var p in Players)
        {
            Flush(p);
        }
    }

    private void Flush(Player player)
    {
        if (player.Outbox.Count == 0)
        {
            return;
        }
        var block = new byte[player.OutboxBytes];
        var offset = 0;
        foreach (var m in player.Outbox)
        {
            GameMessage.StampSequence(m, ++player.OutSequence);
            m.CopyTo(block, offset);
            offset += m.Length;
        }
        player.Outbox.Clear();
        player.OutboxBytes = 0;
        var packed = MessagePacking.Pack(block, CompressionLevel.Fastest);
        _net.Send(player.ConnectionId, CustomData.Create(CustomData.GameModule, 0, packed));
    }

    private void CheckTimeouts()
    {
        var now = Ticks;
        foreach (var p in Players.ToList())
        {
            switch (p.State)
            {
                case PlayerState.Connected when now - p.ConnectedAt > _options.FirstContactTimeout.TotalMilliseconds:
                    RemovePlayer(p, "no first contact", notifyConnection: true);
                    break;
                case PlayerState.Approved when now - p.ConnectedAt > LoadingTimeout.TotalMilliseconds:
                    RemovePlayer(p, "loading took too long", notifyConnection: true);
                    break;
                case PlayerState.InGame when now - p.LastReceive > SilenceTimeout.TotalMilliseconds:
                    RemovePlayer(p, "no data", notifyConnection: true);
                    break;
                case PlayerState.InGame when !Paused && !p.IsHost && now - p.LastActivity > IdleKick.TotalMilliseconds:
                    RemovePlayer(p, "idle", notifyConnection: true);
                    break;
                case PlayerState.InGame when !Paused && !p.IsHost && now - p.LastActivity > IdleWarning.TotalMilliseconds && !p.IdleWarned:
                    p.IdleWarned = true;
                    SendSystemChat(p, "You will be kicked in one minute for being idle.");
                    break;
                case PlayerState.Leaving when now - p.LeftAt > LeavingTimeout.TotalMilliseconds:
                    RemovePlayer(p, "left the game", notifyConnection: true);
                    break;
            }
        }
        CheckCharacters(now);
        CheckTradeRequests(now);
        if (now >= _nextHeroUpdate)
        {
            _nextHeroUpdate = now + (long)HeroUpdateInterval.TotalMilliseconds;
            EndProtection(now);
            SendMovedHeroes();
        }
        if (now >= _nextCalendar)
        {
            _nextCalendar = now + (long)CalendarInterval.TotalMilliseconds;
            foreach (var p in Players.Where(p => p.State == PlayerState.InGame))
            {
                SendCalendar(p);
            }
        }
    }

    /// <summary>Reason codes in <see cref="MessageType.PlayerLeft"/> (as the original passes them to 0x4D6AC0).</summary>
    private enum LeaveReason
    {
        Kicked = 8,
        Disconnected = 9,
    }

    /// <summary>
    /// Frees the player's slot; a player still in the game leaves it first, the others told
    /// <paramref name="leaveReason"/> (by default: kicked if the server closes the connection, else connection lost).
    /// </summary>
    private void RemovePlayer(Player player, string reason, bool notifyConnection, int? leaveReason = null)
    {
        if (_slots[player.Slot] != player)
        {
            return;
        }
        _slots[player.Slot] = null;
        _byConnection.Remove(player.ConnectionId);
        if (notifyConnection)
        {
            Flush(player);
            _net.Disconnect(player.ConnectionId, reason);
        }
        Log.Info($"Player {player} left: {reason}");
        if (player.IsReady)
        {
            Leave(player, leaveReason ?? (int)(notifyConnection ? LeaveReason.Kicked : LeaveReason.Disconnected), requested: false);
        }
        if (player.Slot == HostSlot && !Running && Players.Any(p => p.IsReady) && !Players.Any(p => p.IsReady && p.IsHost))
        {
            // It held the host's slot without being host: it never introduced itself, or had left and was slow to
            // disconnect. The original leaves the others waiting until someone takes the slot; thrown out, one of
            // them can.
            CloseRoom();
            ResetWorld();
        }
        if (player.State == PlayerState.Leaving)
        {
            SendPlayerList();
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// A player leaves the game (0x4D6AC0): the host role and its objects go to others, and every player gets
    /// 0x150 {reason} in its name; the leaver too when it asked to leave, which is what its client waits for
    /// before it closes the connection.
    /// </summary>
    private void Leave(Player player, int reason, bool requested)
    {
        var inWorld = player.State == PlayerState.InGame;
        EndTrade(player);
        SaveCharacter(player);
        player.State = PlayerState.Leaving;
        player.LeftAt = Ticks;
        PlayerCount--;
        if (player.IsHost)
        {
            ReplaceHost();
        }
        if (inWorld)
        {
            TransferObjects(player);
        }
        // What is left of the hero goes with its player; the original keeps it when nobody took the objects.
        _world.Remove(player.Slot);
        var released = _refs.Release(player.Slot);
        if (released > 0)
        {
            Log.Debug($"Released {released} unused object refs of #{player.Slot}");
        }
        _world.Forget(player.Slot);
        _sectors.Forget(player.Slot);
        _parties.Leave(player.Slot);
        _parties.ClearInvitations(player.Slot);
        var body = BitConverter.GetBytes(reason);
        Multicast(MessageType.PlayerLeft, body, player.Slot, p => p != player, toLeaving: true);
        if (requested)
        {
            Send(player, MessageType.PlayerLeft, body, player.Slot);
        }
        PlayerLeft?.Invoke(player);
        if (!_closingRoom && !Players.Any(p => p.IsReady))
        {
            ResetWorld();
        }
    }

    /// <summary>
    /// The last player left: the session starts over, as a new one would. The original locks itself instead
    /// (0x4D6B5B) until its operator steps in.
    /// </summary>
    private void ResetWorld()
    {
        Running = false;
        Starting = false;
        WorldSectors = 0;
        _world.Clear();
        _sectors = new SectorMap();
        _refs = new ObjectRefs();
        _lastTrigger = 0;
        _worldState.Clear();
        _regionKills = new RegionKills();
        _hunt = new HuntLists();
        _parties = new Parties();
        _batters.Clear();
        _hardcore = false;
        _savegame = false;
        Locked = false;
        if (Paused)
        {
            Paused = false;
            _calendar.Resume();
        }
        Password = _options.Password;
        Log.Info("Nobody is left: the world starts over");
        Changed?.Invoke();
    }

    public void KickByLobbyId(int lobbyId, string reason)
    {
        var player = Players.FirstOrDefault(p => p.LobbyId == lobbyId && p.IsReady);
        if (player is not null)
        {
            Kick(player.Slot, reason.Length > 0 ? reason : "kicked by the lobby");
        }
    }

    /// <summary>Kicks with a message to the player first (0x4D6AC0). False if the slot is empty.</summary>
    public bool Kick(int slot, string reason)
    {
        if (slot is < 1 or > 16 || _slots[slot] is not { } player)
        {
            return false;
        }
        SendSystemChat(player, $"You have been kicked: {reason}");
        RemovePlayer(player, $"kicked ({reason})", notifyConnection: true);
        return true;
    }

    /// <summary>
    /// The server stops: every player is told and disconnected, and Closed Net characters are saved on the way out.
    /// Called after <see cref="RunAsync"/> returned.
    /// </summary>
    public void Shutdown()
    {
        foreach (var p in Players.ToList())
        {
            if (p.IsReady)
            {
                SendSystemChat(p, "The server is shutting down.");
            }
            RemovePlayer(p, "server shutdown", notifyConnection: true);
        }
    }
}
