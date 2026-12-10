using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using SacredGameserver.Logging;
using SacredGameserver.Protocol.TinCat;

namespace SacredGameserver.Network;

/// <summary>Events the network layer hands to the game loop.</summary>
public abstract record NetEvent(uint ConnectionId);

public sealed record ConnectionOpened(uint ConnectionId, IPEndPoint RemoteEndPoint) : NetEvent(ConnectionId);

public sealed record ConnectionClosed(uint ConnectionId, string Reason) : NetEvent(ConnectionId);

public sealed record DataReceived(uint ConnectionId, ushort Module, ushort Type, ReadOnlyMemory<byte> Data) : NetEvent(ConnectionId);

/// <summary>Work from outside the network layer (the admin console) that has to run on the game task.</summary>
public sealed record Command(Action Action) : NetEvent(0);

/// <summary>
/// The server side of TinCat over TCP: accepts connections, answers the logon, keeps them alive and turns
/// CUSTOMDATA into <see cref="DataReceived"/> events. Timing follows the values gameserver.exe configures
/// (0x4E8FAA): logon within 10 s, an alive message every 30 s, a connection silent for 70 s is dead.
/// </summary>
public sealed class TinCatServer : IAsyncDisposable
{
    private static readonly TimeSpan LogOnTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AliveInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DeadTimeout = TimeSpan.FromSeconds(70);

    private readonly IPEndPoint _endPoint;
    private readonly int _maxConnections;
    private readonly ChannelWriter<NetEvent> _events;
    private readonly ConcurrentDictionary<uint, TinCatConnection> _connections = new();
    private readonly ConcurrentDictionary<uint, Task> _draining = new();
    private readonly CancellationTokenSource _cts = new();
    private Socket? _listener;
    private Task? _acceptTask;
    private Task? _aliveTask;
    private uint _nextId;

    public TinCatServer(IPEndPoint endPoint, int maxConnections, ChannelWriter<NetEvent> events)
    {
        _endPoint = endPoint;
        _maxConnections = maxConnections;
        _events = events;
    }

    public int ConnectionCount => _connections.Count;

    public void Start()
    {
        _listener = new Socket(_endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        _listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Bind(_endPoint);
        _listener.Listen(16);
        _acceptTask = AcceptLoopAsync(_cts.Token);
        _aliveTask = AliveLoopAsync(_cts.Token);
        Log.Info($"Listening for players on tcp {_endPoint}");
    }

    public bool Send(uint connectionId, ReadOnlyMemory<byte> customData)
    {
        return _connections.TryGetValue(connectionId, out var connection) && connection.Enqueue(customData);
    }

    public void Disconnect(uint connectionId, string reason)
    {
        if (_connections.TryGetValue(connectionId, out var connection))
        {
            connection.Close(reason);
        }
    }

    public IPEndPoint? RemoteEndPoint(uint connectionId) =>
        _connections.TryGetValue(connectionId, out var c) ? c.RemoteEndPoint : null;

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            Socket socket;
            try
            {
                socket = await _listener!.AcceptAsync(token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex)
            {
                Log.Warning($"accept failed: {ex.SocketErrorCode}");
                continue;
            }

            var remote = (IPEndPoint)socket.RemoteEndPoint!;
            if (_connections.Count >= _maxConnections)
            {
                Log.Info($"Refused connection from {remote}: server full");
                socket.Dispose();
                continue;
            }
            socket.NoDelay = true;
            var id = Interlocked.Increment(ref _nextId);
            var connection = new TinCatConnection(id, socket, remote, this);
            _connections[id] = connection;
            Log.Debug($"Connection #{id} from {remote}");
            _ = connection.RunAsync(token);
        }
    }

    private async Task AliveLoopAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                var now = Environment.TickCount64;
                foreach (var c in _connections.Values)
                {
                    if (!c.LoggedOn && now - c.OpenedAt > LogOnTimeout.TotalMilliseconds)
                    {
                        c.Close("no logon");
                    }
                    else if (now - c.LastReceive > DeadTimeout.TotalMilliseconds)
                    {
                        c.Close("timed out");
                    }
                    else if (c.LoggedOn && now - c.LastAliveSent > AliveInterval.TotalMilliseconds)
                    {
                        c.SendAlive();
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    internal void OnLoggedOn(TinCatConnection c) => _events.TryWrite(new ConnectionOpened(c.Id, c.RemoteEndPoint));

    internal void OnData(TinCatConnection c, ushort module, ushort type, ReadOnlyMemory<byte> data) =>
        _events.TryWrite(new DataReceived(c.Id, module, type, data));

    /// <summary>A closed connection sends what it has queued; shutdown waits for that.</summary>
    internal void OnDraining(TinCatConnection c, Task drained)
    {
        _draining[c.Id] = drained;
        _ = drained.ContinueWith(_ => _draining.TryRemove(c.Id, out Task? _), TaskScheduler.Default);
    }

    internal void OnClosed(TinCatConnection c, string reason)
    {
        if (_connections.TryRemove(c.Id, out _) && c.LoggedOn)
        {
            _events.TryWrite(new ConnectionClosed(c.Id, reason));
        }
        Log.Debug($"Connection #{c.Id} closed: {reason}");
    }

    public async ValueTask DisposeAsync()
    {
        _listener?.Dispose();
        foreach (var c in _connections.Values)
        {
            c.Close("server shutdown");
        }
        // The last messages (kicks, the shutdown notice) go out before the connections are cut.
        try
        {
            await Task.WhenAll(_draining.Values).WaitAsync(TinCatConnection.DrainTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_acceptTask is not null)
        {
            await _acceptTask.ConfigureAwait(false);
        }
        if (_aliveTask is not null)
        {
            await _aliveTask.ConfigureAwait(false);
        }
        _cts.Dispose();
    }
}

/// <summary>One player's TCP connection: a read loop and a send queue drained by its own writer.</summary>
internal sealed class TinCatConnection
{
    private readonly Socket _socket;
    private readonly TinCatServer _server;
    private readonly TinCatStream _stream;
    private readonly Channel<(TinCatMessageType Type, ReadOnlyMemory<byte> Body)> _outbox =
        Channel.CreateUnbounded<(TinCatMessageType, ReadOnlyMemory<byte>)>(new UnboundedChannelOptions { SingleReader = true });
    public static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(2);

    private readonly CancellationTokenSource _cts = new();
    private Task? _writer;
    private int _closed;

    public TinCatConnection(uint id, Socket socket, IPEndPoint remote, TinCatServer server)
    {
        Id = id;
        _socket = socket;
        _server = server;
        RemoteEndPoint = remote;
        _stream = new TinCatStream(new NetworkStream(socket, ownsSocket: true));
        OpenedAt = LastReceive = Environment.TickCount64;
    }

    public uint Id { get; }
    public IPEndPoint RemoteEndPoint { get; }
    public bool LoggedOn { get; private set; }
    public long OpenedAt { get; }
    public long LastReceive { get; private set; }
    public long LastAliveSent { get; private set; }

    public async Task RunAsync(CancellationToken serverToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(serverToken, _cts.Token);
        var token = linked.Token;
        var writer = _writer = WriteLoopAsync(token);
        var reason = "closed by peer";
        try
        {
            while (!token.IsCancellationRequested)
            {
                var frame = await _stream.ReadAsync(token).ConfigureAwait(false);
                if (frame is null)
                {
                    break;
                }
                LastReceive = Environment.TickCount64;
                if (!Handle(frame))
                {
                    reason = "logged off";
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            reason = "closed";
        }
        catch (TinCatProtocolException ex)
        {
            reason = $"protocol error: {ex.Message}";
        }
        catch (Exception ex) when (ex is IOException or SocketException or EndOfStreamException)
        {
            reason = "connection lost";
        }
        Close(reason);
        await writer.ConfigureAwait(false);
        await _stream.DisposeAsync().ConfigureAwait(false);
    }

    private bool Handle(TinCatFrame frame)
    {
        switch (frame.Header.Type)
        {
            case TinCatMessageType.LogMeOn:
                if (LoggedOn)
                {
                    return true;
                }
                if (!TinCatLogOn.TryRead(frame.Body, out _))
                {
                    Close("malformed logon");
                    return false;
                }
                LoggedOn = true;
                Post(TinCatMessageType.LogOnAccepted, new TinCatLogOn(Id, "user", "-").ToArray());
                _server.OnLoggedOn(this);
                return true;
            case TinCatMessageType.LogMeOff:
                Post(TinCatMessageType.LogOffAccepted, new TinCatLogOn(Id, "user", "-").ToArray());
                return false;
            case TinCatMessageType.CustomData:
                if (LoggedOn && CustomData.TryRead(frame.Body, out var module, out var type, out var data))
                {
                    _server.OnData(this, module, type, data);
                }
                return true;
            default:
                // TIMESYNC and STAYINGALIVE only refresh LastReceive.
                return true;
        }
    }

    public bool Enqueue(ReadOnlyMemory<byte> customData) => Post(TinCatMessageType.CustomData, customData);

    public void SendAlive()
    {
        LastAliveSent = Environment.TickCount64;
        Post(TinCatMessageType.StayingAlive, new byte[2]);
    }

    private bool Post(TinCatMessageType type, ReadOnlyMemory<byte> body) =>
        Volatile.Read(ref _closed) == 0 && _outbox.Writer.TryWrite((type, body));

    private async Task WriteLoopAsync(CancellationToken token)
    {
        try
        {
            await foreach (var (type, body) in _outbox.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                await _stream.WriteAsync(TinCatHeader.ServerId, Id, type, body, token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
        }
    }

    /// <summary>Stops accepting messages, lets the queued ones go out (a kick reason, for one) and then closes.</summary>
    public void Close(string reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }
        _outbox.Writer.TryComplete();
        _server.OnClosed(this, reason);
        _server.OnDraining(this, ShutdownAfterDrainAsync());
    }

    private async Task ShutdownAfterDrainAsync()
    {
        if (_writer is not null)
        {
            await Task.WhenAny(_writer, Task.Delay(DrainTimeout)).ConfigureAwait(false);
        }
        try
        {
            _socket.Shutdown(SocketShutdown.Both);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
        }
        _cts.Cancel();
    }
}
