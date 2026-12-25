using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SacredGameserver.Configuration;
using SacredGameserver.Protocol;
using SacredGameserver.Protocol.Game;
using SacredGameserver.Protocol.Lobby;
using SacredGameserver.Protocol.TinCat;

namespace SacredGameserver.Tests;

public class LobbyTests
{
    [Fact]
    public async Task RegistersAtTheLobbyAndAnnouncesPlayers()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var lobbyPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await using var server = await TestServer.StartAsync(new ServerOptions
        {
            SessionName = "Lobby test",
            Internet = true,
            LobbyHost = "127.0.0.1",
            LobbyPort = lobbyPort,
        });

        using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
        await using var lobby = new TinCatStream(socket.GetStream());

        var logOn = await lobby.ReadAsync(timeout.Token);
        Assert.Equal(TinCatMessageType.LogMeOn, logOn!.Header.Type);
        Assert.True(TinCatLogOn.TryRead(logOn.Body, out var request));
        Assert.Equal(("user", "passwor"), (request.User, request.Password));
        await lobby.WriteAsync(TinCatHeader.ServerId, 77, TinCatMessageType.LogOnAccepted,
            new TinCatLogOn(77, "user", "-").ToArray(), timeout.Token);

        var (type, data) = await ReadLobbyMessageAsync(lobby, timeout.Token);
        Assert.Equal(LobbyMessageType.ServerLoginRequest, type);
        Assert.Equal(130, data.Length);
        Assert.Equal(0xDDCCBB12u, BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(2)));
        Assert.Equal(130, BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(6)));
        var info = data.AsSpan(LobbyMessage.HeaderSize);
        Assert.Equal("Lobby test", LobbyMessage.ReadText(info[..80]));
        Assert.Equal(server.Port, BinaryPrimitives.ReadInt32LittleEndian(info[88..]));
        Assert.Equal(ServerInfo.NetworkVersion, BinaryPrimitives.ReadInt32LittleEndian(info[104..]));
        Assert.Equal(ProtocolVersion.Check(), BinaryPrimitives.ReadInt32LittleEndian(info[108..]));
        Assert.Equal(ServerInfo.OpenNetChannel, BinaryPrimitives.ReadInt32LittleEndian(info[112..]));

        await lobby.WriteAsync(TinCatHeader.ServerId, 77, TinCatMessageType.CustomData,
            CustomData.Create(CustomData.LobbyModule, 12, LobbyMessage.Create(LobbyMessageType.ServerLoginRequest, [1, 2, 3, 4])),
            timeout.Token);
        (type, data) = await ReadLobbyMessageAsync(lobby, timeout.Token);
        Assert.Equal(LobbyMessageType.ServerChangePublicInfo, type);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, data.AsSpan(LobbyMessage.HeaderSize + 84, 4).ToArray());

        await using var client = await FakeClient.ConnectAsync(server.Port);
        var body = FakeClient.FirstContactBody("Lobbyist");
        BinaryPrimitives.WriteInt32LittleEndian(body, 1234);
        body[6] = 3;
        await client.SendAsync(GameMessage.Create(MessageType.FirstContact, body));
        var welcome = (await client.ReceiveUntilAsync(MessageType.Welcome)).Last();
        Assert.Equal(0x08, welcome.Body[0] & 0x08);

        do
        {
            (type, data) = await ReadLobbyMessageAsync(lobby, timeout.Token);
        }
        while (type != LobbyMessageType.UserJoinedServer);
        var joined = data.AsSpan(LobbyMessage.HeaderSize);
        Assert.Equal(1234, BinaryPrimitives.ReadInt32LittleEndian(joined));
        // The block is the hero's save slot, not the player's slot.
        Assert.Equal(3, BinaryPrimitives.ReadUInt16LittleEndian(joined[4..]));
        listener.Stop();
    }

    [Fact]
    public async Task PlayersAreToldWhenTheLobbyIsLost()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = await TestServer.StartAsync(new ServerOptions
        {
            Internet = true,
            LobbyHost = "127.0.0.1",
            LobbyPort = ((IPEndPoint)listener.LocalEndpoint).Port,
        });
        var (socket, lobby) = await AcceptServerAsync(listener, timeout.Token);
        await using var client = await FakeClient.ConnectAsync(server.Port);
        await client.SendAsync(GameMessage.Create(MessageType.FirstContact, FakeClient.FirstContactBody("Player")));
        await client.ReceiveUntilAsync(MessageType.Welcome);

        await lobby.DisposeAsync();
        socket.Dispose();
        listener.Stop();
        var lost = (await client.ReceiveUntilAsync(MessageType.Error)).Last();
        Assert.Equal(0x15u, BinaryPrimitives.ReadUInt32LittleEndian(lost.Body));
        Assert.Equal(0, lost.Origin);
    }

    [Fact]
    public async Task ShuttingDownLogsOutOfTheLobby()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = await TestServer.StartAsync(new ServerOptions
        {
            Internet = true,
            LobbyHost = "127.0.0.1",
            LobbyPort = ((IPEndPoint)listener.LocalEndpoint).Port,
        });
        var (socket, lobby) = await AcceptServerAsync(listener, timeout.Token);
        using var _ = socket;
        await using var __ = lobby;
        // The server announces itself once it is logged in.
        await ReadLobbyMessageAsync(lobby, timeout.Token);

        var stopped = server.DisposeAsync().AsTask();
        while ((await ReadLobbyMessageAsync(lobby, timeout.Token)).Item1 != LobbyMessageType.ServerLogout)
        {
        }
        await stopped;
        listener.Stop();
    }

    /// <summary>A lobby that accepts the server's logon and login; returns the connection.</summary>
    private static async Task<(TcpClient, TinCatStream)> AcceptServerAsync(TcpListener listener, CancellationToken token)
    {
        var socket = await listener.AcceptTcpClientAsync(token);
        var lobby = new TinCatStream(socket.GetStream());
        await lobby.ReadAsync(token);
        await lobby.WriteAsync(TinCatHeader.ServerId, 77, TinCatMessageType.LogOnAccepted,
            new TinCatLogOn(77, "user", "-").ToArray(), token);
        await ReadLobbyMessageAsync(lobby, token);
        await lobby.WriteAsync(TinCatHeader.ServerId, 77, TinCatMessageType.CustomData,
            CustomData.Create(CustomData.LobbyModule, 12, LobbyMessage.Create(LobbyMessageType.ServerLoginRequest, [1, 2, 3, 4])),
            token);
        return (socket, lobby);
    }

    [Fact]
    public async Task ClosedNetPlayersGetTheirCharacterFromTheLobby()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = await TestServer.StartAsync(new ServerOptions
        {
            Internet = true,
            LobbyHost = "127.0.0.1",
            LobbyPort = ((IPEndPoint)listener.LocalEndpoint).Port,
            ClosedNet = true,
        });
        var (socket, lobby) = await AcceptServerAsync(listener, timeout.Token);
        using var _ = socket;
        await using var __ = lobby;
        await Task.Delay(200);

        async Task<FakeClient> JoinAsync(int lobbyId, byte heroSlot, bool hardcore)
        {
            var client = await FakeClient.ConnectAsync(server.Port);
            var body = FakeClient.FirstContactBody($"Player {lobbyId}");
            BinaryPrimitives.WriteInt32LittleEndian(body, lobbyId);
            body[6] = heroSlot;
            body[FirstContact.HeroOffset + 0xF3] = (byte)(hardcore ? 1 : 0);
            await client.SendAsync(GameMessage.Create(MessageType.FirstContact, body));
            await client.ReceiveUntilAsync(MessageType.Welcome);
            return client;
        }

        async Task<byte[]> RequestedAsync(int lobbyId, short block)
        {
            LobbyMessageType type;
            byte[] data;
            do
            {
                (type, data) = await ReadLobbyMessageAsync(lobby, timeout.Token);
            }
            while (type != LobbyMessageType.ServerRequestsClientsPublicData);
            var request = data.AsSpan(LobbyMessage.HeaderSize);
            Assert.Equal(14, request.Length);
            Assert.Equal(lobbyId, BinaryPrimitives.ReadInt32LittleEndian(request));
            Assert.Equal(block, BinaryPrimitives.ReadInt16LittleEndian(request[4..]));

            // What the lobby sends a server: the save's preview, then the savegame (here a stand-in).
            var save = new byte[556 + 4 + 40];
            save[0xF3] = 1;
            save[^1] = 0x5A;
            var answer = new byte[18 + save.Length];
            BinaryPrimitives.WriteInt32LittleEndian(answer, lobbyId);
            BinaryPrimitives.WriteInt16LittleEndian(answer.AsSpan(4), block);
            BinaryPrimitives.WriteInt32LittleEndian(answer.AsSpan(6), save.Length);
            BinaryPrimitives.WriteInt32LittleEndian(answer.AsSpan(14), save.Length);
            save.CopyTo(answer, 18);
            await lobby.WriteAsync(TinCatHeader.ServerId, 77, TinCatMessageType.CustomData,
                CustomData.Create(CustomData.LobbyModule, 11, LobbyMessage.Create(LobbyMessageType.SendPublicData, answer)),
                timeout.Token);
            return save;
        }

        // The host's character is hardcore, so the session is.
        await using var host = await JoinAsync(1234, 2, hardcore: true);
        var save = await RequestedAsync(1234, 2);
        var loaded = (await host.ReceiveUntilAsync(MessageType.CharacterSavegame)).Last();
        Assert.Equal(save, loaded.Body.ToArray());

        // A softcore hero can't play in it.
        await using var other = await JoinAsync(5678, 1, hardcore: false);
        await RequestedAsync(5678, 1);
        var kick = (await other.ReceiveUntilAsync(MessageType.Kick)).Last();
        Assert.Equal(3, BinaryPrimitives.ReadInt32LittleEndian(kick.Body));
        listener.Stop();
    }

    private static async Task<(LobbyMessageType, byte[])> ReadLobbyMessageAsync(TinCatStream stream, CancellationToken token)
    {
        while (true)
        {
            var frame = await stream.ReadAsync(token) ?? throw new EndOfStreamException();
            if (frame.Header.Type != TinCatMessageType.CustomData)
            {
                continue;
            }
            Assert.True(CustomData.TryRead(frame.Body, out var module, out var type, out var data));
            Assert.Equal(CustomData.LobbyModule, module);
            Assert.Equal(type, BinaryPrimitives.ReadUInt16LittleEndian(data.Span));
            return ((LobbyMessageType)type, data.ToArray());
        }
    }
}
