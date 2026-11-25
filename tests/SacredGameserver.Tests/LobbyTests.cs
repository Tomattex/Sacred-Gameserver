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
