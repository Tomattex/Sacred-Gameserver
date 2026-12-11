using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SacredGameserver.Configuration;
using SacredGameserver.Control;
using SacredGameserver.Protocol;
using SacredGameserver.Protocol.Game;
using SacredGameserver.Protocol.TinCat;

namespace SacredGameserver.Tests;

/// <summary>Runs the whole server on loopback against a scripted client.</summary>
public class SessionTests
{
    private const int GameCalendarSize = 508;

    [Fact]
    public async Task FirstContactIsAnsweredWithWelcomeAndPlayerList()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions { SessionName = "Test" });
        await using var client = await FakeClient.ConnectAsync(server.Port);

        await client.SendAsync(GameMessage.Create(MessageType.FirstContact, FakeClient.FirstContactBody("Seraphim")));
        var messages = await client.ReceiveUntilAsync(MessageType.Calendar);
        messages.AddRange(await client.ReceiveUntilAsync(MessageType.TimeSync));

        // What the original sends a first player (recorded): welcome, calendar, player list, time sync, 3000 refs.
        Assert.Equal(
            [MessageType.Welcome, MessageType.Calendar, MessageType.PlayerList, MessageType.TimeSync],
            messages.Select(m => m.Type));
        var welcome = messages.Single(m => m.Type == MessageType.Welcome);
        Assert.Equal(0, welcome.Origin);
        Assert.Equal(1, welcome.Body[0] & 1);
        Assert.Equal(1, welcome.Body[1]);
        Assert.Equal(GameCalendarSize, messages.Single(m => m.Type == MessageType.Calendar).Body.Length);
        var refs = (await client.ReceiveUntilAsync(MessageType.RequestRefs)).Last();
        Assert.Equal(3000 * 4, refs.Body.Length);
        Assert.Equal(0x11, BitConverter.ToInt32(refs.Body));

        var list = messages.Single(m => m.Type == MessageType.PlayerList);
        Assert.Equal(834 * 17, list.Body.Length);
        Assert.Equal("Seraphim", Utf16(list.Body.Slice(834 + 0x16, 256)));
        Assert.Equal(1, list.Body[834 + 7]);
    }

    [Fact]
    public async Task LanPlayersMayShareLobbyIdZero()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        async Task<FakeClient> JoinAsync(string name)
        {
            var client = await FakeClient.ConnectAsync(server.Port);
            var body = FakeClient.FirstContactBody(name);
            BinaryPrimitives.WriteInt32LittleEndian(body, 0);
            await client.SendAsync(GameMessage.Create(MessageType.FirstContact, body));
            var answer = await client.ReceiveUntilAsync(MessageType.Welcome, MessageType.Refused);
            Assert.Equal(MessageType.Welcome, answer[^1].Type);
            Assert.Equal(0, answer[^1].Body[0] & 0x08);
            return client;
        }
        await using var first = await JoinAsync("First");
        await using var second = await JoinAsync("Second");
    }

    [Fact]
    public async Task WrongVersionIsRefused()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var client = await FakeClient.ConnectAsync(server.Port);

        var body = FakeClient.FirstContactBody("Old");
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(4), ProtocolVersion.Check(2025));
        await client.SendAsync(GameMessage.Create(MessageType.FirstContact, body));

        var refused = (await client.ReceiveUntilAsync(MessageType.Refused)).Last();
        Assert.Equal((uint)RefuseReason.Version, BinaryPrimitives.ReadUInt32LittleEndian(refused.Body));
    }

    [Fact]
    public async Task RefsAndChatReachThePlayers()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await FakeClient.ConnectAsync(server.Port);
        await host.SendAsync(GameMessage.Create(MessageType.FirstContact, FakeClient.FirstContactBody("Host")));
        await host.ReceiveUntilAsync(MessageType.TimeSync);
        await using var joiner = await FakeClient.ConnectAsync(server.Port);
        await joiner.SendAsync(GameMessage.Create(MessageType.FirstContact, FakeClient.FirstContactBody("Joiner")));
        await joiner.ReceiveUntilAsync(MessageType.TimeSync);

        await host.SendAsync(GameMessage.Create(MessageType.RequestRefs, BitConverter.GetBytes(100), origin: 0, sender: 1));
        var initial = (await host.ReceiveUntilAsync(MessageType.RequestRefs)).Last();
        Assert.Equal(3000 * 4, initial.Body.Length);
        var refs = (await host.ReceiveUntilAsync(MessageType.RequestRefs)).Last();
        Assert.Equal(400, refs.Body.Length);
        Assert.Equal(0x11 + 3000, BitConverter.ToInt32(refs.Body));

        var chat = new byte[0x104];
        Encoding.Unicode.GetBytes("hola", chat.AsSpan(4));
        await host.SendAsync(GameMessage.Create(MessageType.ChatPublic, chat, origin: 0, sender: 1));
        var heard = (await joiner.ReceiveUntilAsync(MessageType.ChatPublic)).Last();
        Assert.Equal(1, heard.Origin);
        Assert.Equal("hola", Utf16(heard.Body[4..]));
    }

    [Fact]
    public async Task ControlSocketRunsCommands()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sacredgs-{Guid.NewGuid():N}.sock");
        await using var server = await TestServer.StartAsync(new ServerOptions { ControlPath = path });
        await using var client = await FakeClient.ConnectAsync(server.Port);
        await client.SendAsync(GameMessage.Create(MessageType.FirstContact, FakeClient.FirstContactBody("Seraphim")));
        await client.ReceiveUntilAsync(MessageType.TimeSync);

        var status = await ControlSocket.SendAsync(path, "status", CancellationToken.None);
        Assert.StartsWith("1 player(s)", status);
        Assert.Contains("#1 Seraphim", status);
        Assert.Equal("Nobody in slot 5", await ControlSocket.SendAsync(path, "kick 5", CancellationToken.None));
        Assert.Equal("Sent", await ControlSocket.SendAsync(path, "say hola", CancellationToken.None));
        var said = (await client.ReceiveUntilAsync(MessageType.ChatPublic)).Last();
        Assert.Equal(0, said.Origin);
        Assert.Equal("hola", Utf16(said.Body[4..]));
    }

    [Fact]
    public async Task PlayersAreToldWhenTheServerStops()
    {
        var server = await TestServer.StartAsync(new ServerOptions());
        await using var client = await FakeClient.ConnectAsync(server.Port);
        await client.SendAsync(GameMessage.Create(MessageType.FirstContact, FakeClient.FirstContactBody("Seraphim")));
        await client.ReceiveUntilAsync(MessageType.TimeSync);

        await server.DisposeAsync();
        var notice = (await client.ReceiveUntilAsync(MessageType.ChatPublic)).Last();
        Assert.Equal("The server is shutting down.", Utf16(notice.Body[4..]));
    }

    private static string Utf16(ReadOnlySpan<byte> data)
    {
        var n = 0;
        while (n * 2 + 1 < data.Length && (data[n * 2] | data[n * 2 + 1]) != 0)
        {
            n++;
        }
        return Encoding.Unicode.GetString(data[..(n * 2)]);
    }
}

internal sealed class TestServer : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private Task _run = Task.CompletedTask;

    public int Port { get; private init; }

    public static async Task<TestServer> StartAsync(ServerOptions options)
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        options.TcpPort = port;
        options.LanPort = 0;
        options.BindAddress = IPAddress.Loopback;
        options.PublicAddress = IPAddress.Loopback;
        options.LogFile = null;
        options.DataCheck = DataCheckMode.FirstPlayer;
        var server = new TestServer { Port = port };
        server._run = new ServerHost(options).RunAsync(server._cts.Token);
        await Task.Delay(100);
        return server;
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        try
        {
            await _run;
        }
        catch (OperationCanceledException)
        {
        }
    }
}

internal sealed class FakeClient : IAsyncDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private readonly TcpClient _tcp;
    private readonly TinCatStream _stream;
    private uint _id;

    private FakeClient(TcpClient tcp)
    {
        _tcp = tcp;
        _stream = new TinCatStream(tcp.GetStream());
    }

    public static async Task<FakeClient> ConnectAsync(int port, IPAddress? address = null)
    {
        var tcp = new TcpClient();
        await tcp.ConnectAsync(address ?? IPAddress.Loopback, port);
        var client = new FakeClient(tcp);
        using var cts = new CancellationTokenSource(Timeout);
        await client._stream.WriteAsync(0, TinCatHeader.LogOnDestination, TinCatMessageType.LogMeOn,
            new TinCatLogOn(TinCatHeader.LogOnDestination, "user", "passwor").ToArray(), cts.Token);
        var frame = await client._stream.ReadAsync(cts.Token);
        Assert.Equal(TinCatMessageType.LogOnAccepted, frame!.Header.Type);
        Assert.True(TinCatLogOn.TryRead(frame.Body, out var accepted));
        client._id = accepted.ConnectionId;
        return client;
    }

    public static byte[] FirstContactBody(string name)
    {
        var body = new byte[FirstContact.MinimumSize];
        BinaryPrimitives.WriteInt32LittleEndian(body, -1);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(4), ProtocolVersion.Check());
        body[7] = 1;
        body[8] = 2;
        // hero level, checked against the session's difficulty bracket
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(FirstContact.HeroOffset), 5);
        Encoding.Unicode.GetBytes(name, body.AsSpan(FirstContact.NameOffset));
        return body;
    }

    public async Task SendAsync(byte[] message)
    {
        using var cts = new CancellationTokenSource(Timeout);
        var packed = MessagePacking.Pack(message);
        await _stream.WriteAsync(_id, TinCatHeader.ServerId, TinCatMessageType.CustomData,
            CustomData.Create(CustomData.GameModule, 0, packed), cts.Token);
    }

    private readonly Queue<GameMessage> _pending = new();

    // A read that outlasted its caller's wait goes on for the next caller, so no frame is ever cut in half.
    private Task<TinCatFrame?>? _read;

    /// <summary>The next frame (null: the server closed), or false when none came within <paramref name="wait"/>.</summary>
    private async Task<(bool Got, TinCatFrame? Frame)> NextFrameAsync(TimeSpan wait)
    {
        _read ??= _stream.ReadAsync(CancellationToken.None).AsTask();
        if (await Task.WhenAny(_read, Task.Delay(wait)) != _read)
        {
            return (false, null);
        }
        var frame = await _read;
        _read = null;
        return (true, frame);
    }

    /// <summary>Collects messages up to and including the first of one of <paramref name="types"/>.</summary>
    public async Task<List<GameMessage>> ReceiveUntilAsync(params ushort[] types)
    {
        var deadline = DateTime.UtcNow + Timeout;
        var seen = new List<GameMessage>();
        while (true)
        {
            while (_pending.TryDequeue(out var m))
            {
                seen.Add(m);
                if (types.Contains(m.Type))
                {
                    return seen;
                }
            }
            var (got, next) = await NextFrameAsync(deadline - DateTime.UtcNow);
            if (!got)
            {
                throw new TimeoutException($"none of {string.Join(", ", types.Select(t => $"0x{t:X3}"))} within {Timeout}");
            }
            var frame = next ?? throw new EndOfStreamException();
            if (frame.Header.Type != TinCatMessageType.CustomData)
            {
                continue;
            }
            Assert.True(CustomData.TryRead(frame.Body, out var module, out _, out var data));
            Assert.Equal(CustomData.GameModule, module);
            Assert.True(MessagePacking.TryUnpack(data.Span, out var block, out var error), error);
            foreach (var m in GameMessage.Split(block))
            {
                Assert.True(m.ChecksumValid);
                _pending.Enqueue(m);
            }
        }
    }

    /// <summary>The server closed the connection (seen by <see cref="ReceiveForAsync"/>).</summary>
    public bool Closed { get; private set; }

    /// <summary>Collects every game message that arrives within <paramref name="duration"/>.</summary>
    public async Task<List<GameMessage>> ReceiveForAsync(TimeSpan duration)
    {
        var deadline = DateTime.UtcNow + duration;
        var seen = new List<GameMessage>(_pending);
        _pending.Clear();
        while (true)
        {
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero)
            {
                return seen;
            }
            var (got, frame) = await NextFrameAsync(left);
            if (!got)
            {
                return seen;
            }
            if (frame is null)
            {
                Closed = true;
                return seen;
            }
            if (frame.Header.Type == TinCatMessageType.CustomData &&
                CustomData.TryRead(frame.Body, out _, out _, out var data) &&
                MessagePacking.TryUnpack(data.Span, out var block, out _))
            {
                seen.AddRange(GameMessage.Split(block));
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stream.DisposeAsync();
        _tcp.Dispose();
    }
}
