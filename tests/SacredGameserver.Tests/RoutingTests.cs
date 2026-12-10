using System.Buffers.Binary;
using SacredGameserver.Configuration;
using SacredGameserver.Game;
using SacredGameserver.Protocol.Game;
using static SacredGameserver.Tests.SectorTests;

namespace SacredGameserver.Tests;

public class RoutingTests
{
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(300);

    /// <summary>Joins, enters the world (the first player as host) and loads <paramref name="sector"/>.</summary>
    private static async Task<FakeClient> EnterAsync(TestServer server, int slot, int sector)
    {
        var client = await JoinAsync(server, $"Player{slot}");
        if (slot == 1)
        {
            await client.SendAsync(GameMessage.Create(0x018, BitConverter.GetBytes(100), 1, 1));
            await client.ReceiveUntilAsync(0x018);
        }
        else
        {
            await client.SendAsync(GameMessage.Create(0x017, [], slot, slot));
            await client.ReceiveUntilAsync(0x017);
        }
        await client.SendAsync(GameMessage.Create(MessageType.SectorChange, SectorChange(sector, 0, [sector], []), slot, slot));
        await client.ReceiveUntilAsync(MessageType.SectorChange);
        return client;
    }

    /// <summary>0x163 {u32 ref, u32 flags, i32 x, i32 y, u32 layer, u32 sector, ...}.</summary>
    private static byte[] MoveUpdate(int reference, int sector)
    {
        var body = new byte[32];
        BinaryPrimitives.WriteInt32LittleEndian(body, reference);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(8), 5000);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(12), 6000);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(20), sector);
        return body;
    }

    [Fact]
    public async Task MovementsReachThePlayersWithTheSectorThatHaveTheCreature()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await EnterAsync(server, 1, 100);
        await using var near = await EnterAsync(server, 2, 100);
        await using var far = await EnterAsync(server, 3, 300);
        await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(0x20, 50, 100), 1, 1));
        await near.ReceiveUntilAsync(WorldCache.CreatePos);
        await far.ReceiveUntilAsync(WorldCache.CreatePos);

        await host.SendAsync(GameMessage.Create(0x163, MoveUpdate(0x20, 100), 1, 1));
        Assert.Equal(1, (await near.ReceiveUntilAsync(0x163)).Last().Origin);
        Assert.DoesNotContain(await far.ReceiveForAsync(Quiet), m => m.Type == 0x163);

        // The creature walks into sector 300: now only the player that has that sector loaded hears of it.
        await host.SendAsync(GameMessage.Create(0x163, MoveUpdate(0x20, 300), 1, 1));
        await far.ReceiveUntilAsync(0x163);
        Assert.DoesNotContain(await near.ReceiveForAsync(Quiet), m => m.Type == 0x163);
    }

    [Fact]
    public async Task OnlyCreaturesMove()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await EnterAsync(server, 1, 100);
        await using var near = await EnterAsync(server, 2, 100);
        await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(0x21, 886, 100), 1, 1));
        await near.ReceiveUntilAsync(WorldCache.CreatePos);

        // Type 886 is no creature: the original's copy stays in sector 100, so the move still goes there.
        await host.SendAsync(GameMessage.Create(0x163, MoveUpdate(0x21, 300), 1, 1));
        await near.ReceiveUntilAsync(0x163);
        await host.SendAsync(GameMessage.Create(0x163, MoveUpdate(0x21, 300), 1, 1));
        await near.ReceiveUntilAsync(0x163);
    }

    [Fact]
    public async Task MessagesForOnePlayerOrNobodyStayThere()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await EnterAsync(server, 1, 100);
        await using var second = await EnterAsync(server, 2, 100);
        await using var third = await EnterAsync(server, 3, 100);

        var toSecond = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(toSecond, 2);
        await host.SendAsync(GameMessage.Create(0x180, toSecond, 1, 1));
        await host.SendAsync(GameMessage.Create(0x12B, new byte[16], 1, 1));
        await host.SendAsync(GameMessage.Create(0x18E, new byte[8], 1, 1));

        static IEnumerable<int> Sent(List<GameMessage> messages) =>
            messages.Where(m => m.Type is 0x180 or 0x12B or 0x18E).Select(m => (int)m.Type);
        Assert.Equal([0x180, 0x18E], Sent(await second.ReceiveForAsync(Quiet)));
        Assert.Equal([0x18E], Sent(await third.ReceiveForAsync(Quiet)));
    }

    [Fact]
    public async Task OpeningAChestAnswersTheOpenerAndTellsThePlayersAround()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await EnterAsync(server, 1, 100);
        await using var joiner = await EnterAsync(server, 2, 100);
        await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(0x30, 400, 100), 1, 1));
        await joiner.ReceiveUntilAsync(WorldCache.CreatePos);

        await joiner.SendAsync(GameMessage.Create(0x18C, BitConverter.GetBytes(0x30), 2, 2));
        var opened = (await joiner.ReceiveUntilAsync(0x18B)).Last();
        Assert.Equal(0x30, BinaryPrimitives.ReadInt32LittleEndian(opened.Body));
        Assert.Equal(2, (await host.ReceiveUntilAsync(0x18C)).Last().Origin);

        // Already open: nothing happens.
        await host.SendAsync(GameMessage.Create(0x18C, BitConverter.GetBytes(0x30), 1, 1));
        Assert.DoesNotContain(await joiner.ReceiveForAsync(Quiet), m => m.Type == 0x18C);
        Assert.DoesNotContain(await host.ReceiveForAsync(Quiet), m => m.Type == 0x18B);
    }

    [Fact]
    public async Task AskingForAnObjectMakesThePlayerItsOwner()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await EnterAsync(server, 1, 100);
        await using var joiner = await EnterAsync(server, 2, 100);
        await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(0x20, 50, 100), 1, 1));
        await joiner.ReceiveUntilAsync(WorldCache.CreatePos);

        await joiner.SendAsync(GameMessage.Create(0x172, BitConverter.GetBytes(0x20), 2, 2));
        foreach (var client in new[] { host, joiner })
        {
            var owner = (await client.ReceiveUntilAsync(MessageType.ObjectOwner)).Last();
            Assert.Equal(0, owner.Origin);
            Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(owner.Body[4..]));
        }
    }

    [Fact]
    public async Task IgnoredPlayersChatStaysAway()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await JoinAsync(server, "Host");
        await using var joiner = await JoinAsync(server, "Joiner");
        // A time sync round trip each time, so the server has the joiner's request before the host speaks.
        await joiner.SendAsync(GameMessage.Create(0x007, BitConverter.GetBytes(1), 2, 2));
        await joiner.SendAsync(GameMessage.Create(MessageType.TimeSync, new byte[16], 2, 2));
        await joiner.ReceiveUntilAsync(MessageType.TimeSyncReply);
        await host.SendAsync(GameMessage.Create(MessageType.ChatPublic, ChatBody("hello"), 1, 1));
        Assert.DoesNotContain(await joiner.ReceiveForAsync(Quiet), m => m.Type == MessageType.ChatPublic);

        await joiner.SendAsync(GameMessage.Create(0x006, BitConverter.GetBytes(1), 2, 2));
        await joiner.SendAsync(GameMessage.Create(MessageType.TimeSync, new byte[16], 2, 2));
        await joiner.ReceiveUntilAsync(MessageType.TimeSyncReply);
        await host.SendAsync(GameMessage.Create(MessageType.ChatPublic, ChatBody("again"), 1, 1));
        await joiner.ReceiveUntilAsync(MessageType.ChatPublic);
    }

    [Fact]
    public async Task TheHostLocksTheSessionAndHandsItOver()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await JoinAsync(server, "Host");
        await using var joiner = await JoinAsync(server, "Joiner");

        await joiner.SendAsync(GameMessage.Create(0x01A, [], 2, 2));
        var refused = (await joiner.ReceiveUntilAsync(MessageType.Error)).Last();
        Assert.Equal(0x64u, BinaryPrimitives.ReadUInt32LittleEndian(refused.Body));

        await host.SendAsync(GameMessage.Create(0x01A, [], 1, 1));
        await host.ReceiveUntilAsync(0x01A);
        await joiner.ReceiveUntilAsync(0x01A);
        await using (var late = await FakeClient.ConnectAsync(server.Port))
        {
            await late.ReceiveForAsync(Quiet);
            Assert.True(late.Closed);
        }

        await host.SendAsync(GameMessage.Create(0x15B, [2], 1, 1));
        await joiner.ReceiveUntilAsync(MessageType.YouAreHost);
        await joiner.SendAsync(GameMessage.Create(0x019, [], 2, 2));
        await host.ReceiveUntilAsync(0x019);
    }

    [Fact]
    public async Task PausingTellsTheOthersOnce()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await JoinAsync(server, "Host");
        await using var joiner = await JoinAsync(server, "Joiner");
        await joiner.SendAsync(GameMessage.Create(0x135, [], 2, 2));
        await host.ReceiveUntilAsync(0x135);
        await joiner.SendAsync(GameMessage.Create(0x135, [], 2, 2));
        await joiner.SendAsync(GameMessage.Create(0x134, [], 2, 2));
        Assert.Equal([0x134], (await host.ReceiveForAsync(Quiet)).Where(m => m.Type is 0x134 or 0x135).Select(m => (int)m.Type));
        Assert.DoesNotContain(await joiner.ReceiveForAsync(Quiet), m => m.Type is 0x134 or 0x135);
    }

    private static byte[] ChatBody(string text)
    {
        var body = new byte[0x104];
        System.Text.Encoding.Unicode.GetBytes(text, body.AsSpan(4));
        return body;
    }
}
