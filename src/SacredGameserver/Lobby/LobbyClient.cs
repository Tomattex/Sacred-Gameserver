using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using SacredGameserver.Logging;
using SacredGameserver.Protocol.Lobby;
using SacredGameserver.Protocol.TinCat;

namespace SacredGameserver.Lobby;

/// <summary>What the lobby asks of the session.</summary>
public interface ILobbySession
{
    ServerInfo CurrentInfo(IPAddress externalAddress);
    void KickByLobbyId(int lobbyId, string reason);
    void Announce(string text);
    void LobbyShutdown(string text);

    /// <summary>The connection to the lobby was lost after a login (0x037 / 0x039).</summary>
    void LobbyLost();

    /// <summary>Logged in again after losing the lobby (0x03B).</summary>
    void LobbyBack();

    /// <summary>A player's public data block from the lobby (SendPublicData), e.g. a Closed Net character.</summary>
    void CharacterReceived(int lobbyId, int block, byte[] data);
}

/// <summary>
/// Registers the session at a lobby server and keeps its entry current: player count and flags, players joining
/// and leaving. Reconnects when the lobby goes away. Everything it sends goes through one queue, so callers on the
/// game task never wait for the network.
/// </summary>
public sealed class LobbyClient : IAsyncDisposable
{
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AliveInterval = TimeSpan.FromSeconds(30);

    /// <summary>The most public data one lobby message carries (the Kryotek lobby's limit).</summary>
    private const int MaxPublicData = 0x20000;

    // LobbyResult codes.
    private const int ChangePublicInfoSuccess = 5;
    private const int ChangePublicDataSuccess = 12;

    private readonly string _host;
    private readonly int _port;
    private readonly ILobbySession _session;
    private readonly Channel<byte[]> _outbox = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _cts = new();
    private readonly HashSet<(int LobbyId, int Slot)> _announced = [];
    private Task? _run;
    private IPAddress _externalAddress = IPAddress.Any;
    private volatile bool _loggedIn;

    public LobbyClient(string host, int port, ILobbySession session)
    {
        _host = host;
        _port = port;
        _session = session;
    }

    public void Start() => _run = RunAsync(_cts.Token);

    /// <summary>Registered at the lobby (0x48D100).</summary>
    public bool LoggedIn => _loggedIn;

    /// <summary>The connection was lost after a login and hasn't come back yet.</summary>
    private bool _lost;

    /// <summary>Sends the current server info (players, flags) if logged in.</summary>
    public void UpdateInfo()
    {
        if (_loggedIn)
        {
            Enqueue(LobbyMessageType.ServerChangePublicInfo, _session.CurrentInfo(_externalAddress).ToArray());
        }
    }

    /// <summary>
    /// UserJoinedServer {permId, block, first} (0x48D130); the block is the hero's save slot (first contact +0x006).
    /// Players without a lobby id (0 on a LAN) are left out.
    /// </summary>
    public void PlayerJoined(int lobbyId, int block)
    {
        if (lobbyId <= 0)
        {
            return;
        }
        lock (_announced)
        {
            _announced.Add((lobbyId, block));
        }
        if (_loggedIn)
        {
            Enqueue(LobbyMessageType.UserJoinedServer, UserJoined(lobbyId, block, reannounce: false));
        }
    }

    public void PlayerLeft(int lobbyId, int block)
    {
        if (lobbyId <= 0)
        {
            return;
        }
        lock (_announced)
        {
            _announced.Remove((lobbyId, block));
        }
        if (_loggedIn)
        {
            Enqueue(LobbyMessageType.UserLeftServer, BitConverter.GetBytes(lobbyId));
        }
    }

    /// <summary>
    /// Asks the lobby for a player's character (ServerRequestsClientsPublicData {i32 permId, i16 block, i32 offset,
    /// i32 length}, 0x48CCC0); the lobby answers with SendPublicData. The original has the request but never
    /// makes it.
    /// </summary>
    public void RequestCharacter(int lobbyId, int block)
    {
        if (lobbyId <= 0 || block is < 1 or > 8 || !_loggedIn)
        {
            return;
        }
        var body = new byte[14];
        BinaryPrimitives.WriteInt32LittleEndian(body, lobbyId);
        BinaryPrimitives.WriteInt16LittleEndian(body.AsSpan(4), (short)block);
        Enqueue(LobbyMessageType.ServerRequestsClientsPublicData, body);
        Log.Info($"Asked the lobby for the character of lobby id {lobbyId}, block {block}");
    }

    /// <summary>
    /// Stores a player's character at the lobby (ReceiveClientPublicDataFromServer {i32 permId, i16 block, i32 size,
    /// i32 offset, i32 length, data}); the data has the layout the lobby sends: preview, i32 zlib length, u32 plain
    /// length, zlib. The lobby answers with a LobbyResult. Returns false when not registered.
    /// </summary>
    public bool StoreCharacter(int lobbyId, int block, ReadOnlySpan<byte> data)
    {
        if (lobbyId <= 0 || block is < 1 or > 8 || !_loggedIn)
        {
            return false;
        }
        if (data.Length > MaxPublicData)
        {
            Log.Error($"Character of lobby id {lobbyId} is {data.Length} bytes, over the lobby's {MaxPublicData}");
            return false;
        }
        var body = new byte[18 + data.Length];
        BinaryPrimitives.WriteInt32LittleEndian(body, lobbyId);
        BinaryPrimitives.WriteInt16LittleEndian(body.AsSpan(4), (short)block);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(6), data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(14), data.Length);
        data.CopyTo(body.AsSpan(18));
        Enqueue(LobbyMessageType.ReceiveClientPublicDataFromServer, body);
        return true;
    }

    private static byte[] UserJoined(int lobbyId, int block, bool reannounce)
    {
        var body = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(body, lobbyId);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(4), (ushort)block);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(6), (ushort)(reannounce ? 0 : 1));
        return body;
    }

    private void Enqueue(LobbyMessageType type, ReadOnlySpan<byte> payload) =>
        _outbox.Writer.TryWrite(CustomData.Create(CustomData.LobbyModule, (ushort)type, LobbyMessage.Create(type, payload)));

    private async Task RunAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await SessionAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is SocketException or IOException or TinCatProtocolException or EndOfStreamException)
            {
                Log.Warning($"Lobby {_host}:{_port}: {ex.Message}");
            }
            _loggedIn = false;
            try
            {
                await Task.Delay(ReconnectDelay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task SessionAsync(CancellationToken token)
    {
        Log.Info($"Connecting to the lobby at {_host}:{_port}");
        using var tcp = new TcpClient { NoDelay = true };
        await tcp.ConnectAsync(_host, _port, token).ConfigureAwait(false);
        await using var stream = new TinCatStream(tcp.GetStream());

        await stream.WriteAsync(0, TinCatHeader.LogOnDestination, TinCatMessageType.LogMeOn,
            new TinCatLogOn(TinCatHeader.LogOnDestination, "user", "passwor").ToArray(), token).ConfigureAwait(false);
        var accepted = await stream.ReadAsync(token).ConfigureAwait(false);
        if (accepted?.Header.Type != TinCatMessageType.LogOnAccepted || !TinCatLogOn.TryRead(accepted.Body, out var logOn))
        {
            throw new IOException("the lobby did not accept the logon");
        }
        var id = logOn.ConnectionId;

        // Drop what was queued while disconnected; the login carries the current state.
        while (_outbox.Reader.TryRead(out _))
        {
        }
        Enqueue(LobbyMessageType.ServerLoginRequest, _session.CurrentInfo(_externalAddress).ToArray());
        _loggedIn = true;
        if (_lost)
        {
            _lost = false;
            _session.LobbyBack();
        }
        lock (_announced)
        {
            foreach (var (lobbyId, block) in _announced)
            {
                Enqueue(LobbyMessageType.UserJoinedServer, UserJoined(lobbyId, block, reannounce: true));
            }
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
        var writer = WriteLoopAsync(stream, id, linked.Token);
        try
        {
            while (true)
            {
                var frame = await stream.ReadAsync(token).ConfigureAwait(false) ?? throw new EndOfStreamException("lobby closed the connection");
                if (frame.Header.Type == TinCatMessageType.CustomData &&
                    CustomData.TryRead(frame.Body, out var module, out _, out var data) &&
                    module == CustomData.LobbyModule &&
                    LobbyMessage.TryRead(data, out var type, out var payload))
                {
                    OnMessage(type, payload.Span);
                }
            }
        }
        finally
        {
            _loggedIn = false;
            if (!token.IsCancellationRequested)
            {
                _lost = true;
                _session.LobbyLost();
            }
            await linked.CancelAsync().ConfigureAwait(false);
            await writer.ConfigureAwait(false);
        }
    }

    private async Task WriteLoopAsync(TinCatStream stream, uint id, CancellationToken token)
    {
        var lastSend = Environment.TickCount64;
        try
        {
            while (!token.IsCancellationRequested)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
                wait.CancelAfter(AliveInterval);
                try
                {
                    var data = await _outbox.Reader.ReadAsync(wait.Token).ConfigureAwait(false);
                    await stream.WriteAsync(id, TinCatHeader.ServerId, TinCatMessageType.CustomData, data, token).ConfigureAwait(false);
                    lastSend = Environment.TickCount64;
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                }
                if (Environment.TickCount64 - lastSend >= AliveInterval.TotalMilliseconds)
                {
                    await stream.WriteAsync(id, TinCatHeader.ServerId, TinCatMessageType.StayingAlive, new byte[2], token).ConfigureAwait(false);
                    lastSend = Environment.TickCount64;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
        }
    }

    private void OnMessage(LobbyMessageType type, ReadOnlySpan<byte> payload)
    {
        switch (type)
        {
            case LobbyMessageType.ServerLoginRequest or LobbyMessageType.ServerLoginResult when payload.Length >= 4:
                _externalAddress = new IPAddress(payload[..4]);
                Log.Info($"Registered at the lobby, internet address {_externalAddress}");
                UpdateInfo();
                break;
            case LobbyMessageType.LobbyResult when payload.Length >= 4:
                // {i32 result, i32 action}: 0 ok, 5 public info changed, 12 public data (a character) stored.
                var result = BinaryPrimitives.ReadInt32LittleEndian(payload);
                var action = payload.Length >= 8 ? BinaryPrimitives.ReadInt32LittleEndian(payload[4..]) : 0;
                if (result == ChangePublicDataSuccess)
                {
                    Log.Info("The lobby stored the character");
                }
                else if (result is not (0 or ChangePublicInfoSuccess))
                {
                    Log.Warning($"Lobby answered {(LobbyMessageType)action} with result {result}");
                }
                break;
            case LobbyMessageType.Kick:
                Log.Warning($"The lobby closed our registration: {LobbyMessage.ReadText(payload)}");
                break;
            case LobbyMessageType.UserKickedFromServer when payload.Length >= 8:
                var lobbyId = BinaryPrimitives.ReadInt32LittleEndian(payload);
                var text = payload.Length > 8 ? LobbyMessage.ReadText(payload[8..]) : "";
                _session.KickByLobbyId(lobbyId, text);
                break;
            case LobbyMessageType.ServerImportantMessage when payload.Length >= 1:
                _session.Announce(LobbyMessage.ReadText(payload[1..Math.Min(payload.Length, 257)]));
                break;
            case LobbyMessageType.ServerShutdown:
                _session.LobbyShutdown(LobbyMessage.ReadText(payload));
                break;
            case LobbyMessageType.SendPublicData when payload.Length >= 18:
                // {i32 permId, i16 block, i32 size, i32 offset, i32 length, data}; the original queues it whole
                // (0x48F19B) and does not join a transfer split in parts.
                var length = BinaryPrimitives.ReadInt32LittleEndian(payload[14..]);
                if (length < 0 || length > payload.Length - 18)
                {
                    Log.Warning($"Lobby public data of {length} bytes in a message of {payload.Length} ignored");
                    break;
                }
                _session.CharacterReceived(BinaryPrimitives.ReadInt32LittleEndian(payload),
                    BinaryPrimitives.ReadInt16LittleEndian(payload[4..]), payload.Slice(18, length).ToArray());
                break;
            default:
                Log.Debug($"Lobby message {type} ({payload.Length} bytes) ignored");
                break;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_loggedIn)
        {
            // Characters saved on the way out are still queued.
            for (var waited = 0; _outbox.Reader.Count > 0 && _loggedIn && waited < 5000; waited += 50)
            {
                await Task.Delay(50).ConfigureAwait(false);
            }
            Enqueue(LobbyMessageType.ServerLogout, _session.CurrentInfo(_externalAddress).ToArray());
            await Task.Delay(200).ConfigureAwait(false);
        }
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_run is not null)
        {
            await _run.ConfigureAwait(false);
        }
        _cts.Dispose();
    }
}
