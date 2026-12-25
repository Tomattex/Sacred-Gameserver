using System.Buffers.Binary;
using SacredGameserver.Configuration;
using SacredGameserver.Game;
using SacredGameserver.Protocol.Game;

namespace SacredGameserver.Tests;

public class SectorTests
{
    /// <summary>A 0x16F body whose data starts with the object's own header (0xFEEDF00D ...).</summary>
    internal static byte[] CreatePos(int reference, int type, int sector, uint flags = 0, int x = 1000, int y = 2000)
    {
        var body = new byte[24 + 40];
        var data = body.AsSpan(24);
        BinaryPrimitives.WriteInt32LittleEndian(body, reference);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4), type);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(8), x);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(12), y);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(20), sector);
        BinaryPrimitives.WriteUInt32LittleEndian(data, 0xFEEDF00D);
        BinaryPrimitives.WriteInt32LittleEndian(data[4..], reference);
        BinaryPrimitives.WriteInt32LittleEndian(data[8..], type);
        BinaryPrimitives.WriteUInt32LittleEndian(data[12..], flags);
        BinaryPrimitives.WriteUInt16LittleEndian(data[16..], (ushort)sector);
        BinaryPrimitives.WriteInt32LittleEndian(data[18..], x);
        BinaryPrimitives.WriteInt32LittleEndian(data[22..], y);
        return body;
    }

    /// <summary>A 0x16E body of a carried (ethereal) object, which is nowhere.</summary>
    internal static byte[] Carried(int reference, int type)
    {
        var body = CreatePos(reference, type, 0, WorldCache.Ethereal, 0, 0);
        return [.. body[..8], .. body[24..]];
    }

    internal static byte[] SectorChange(int current, int previous, int[] entered, int[] left, int freeRefs = 2000)
    {
        var body = new byte[0x3E];
        BinaryPrimitives.WriteUInt16LittleEndian(body, (ushort)current);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(2), (ushort)previous);
        for (var i = 0; i < entered.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(4 + i * 2), (ushort)entered[i]);
        }
        for (var i = 0; i < left.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(0x16 + i * 2), (ushort)left[i]);
        }
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(0x3A), freeRefs);
        return body;
    }

    internal static async Task<FakeClient> JoinAsync(TestServer server, string name)
    {
        var client = await FakeClient.ConnectAsync(server.Port);
        await client.SendAsync(GameMessage.Create(MessageType.FirstContact, FakeClient.FirstContactBody(name)));
        await client.ReceiveUntilAsync(MessageType.TimeSync);
        return client;
    }

    [Fact]
    public async Task EnteringSectorsSendsTheirObjectsTheEchoAndMastership()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await JoinAsync(server, "Host");
        await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(1, 3, 100), 1, 1));
        await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(0x20, 50, 100), 1, 1));
        await host.SendAsync(GameMessage.Create(WorldCache.Create, Carried(0x21, 50), 1, 1));
        await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(0x22, 50, 300), 1, 1));
        await host.SendAsync(GameMessage.Create(MessageType.SectorChange, SectorChange(100, 0, [100, 101], []), 1, 1));

        var messages = await host.ReceiveUntilAsync(MessageType.SectorMaster);
        var objects = messages.Where(m => m.Type is WorldCache.UpdatePos or WorldCache.CreatePos).ToList();
        // Not its own hero, not the ethereal object, not the one in a sector it didn't enter; the host created the
        // object, so it gets an update.
        var update = Assert.Single(objects);
        Assert.Equal(WorldCache.UpdatePos, update.Type);
        Assert.Equal(0x20, BinaryPrimitives.ReadInt32LittleEndian(update.Body));
        Assert.Equal(0, update.Origin);

        var echo = messages.Single(m => m.Type == MessageType.SectorChange);
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(echo.Body));
        Assert.Equal([1, 1], echo.Body.Slice(0x28, 2).ToArray());
        Assert.Equal([1, 1], echo.Body.Slice(0x31, 2).ToArray());
        Assert.Equal(0, echo.Body[0x2A]);
    }

    [Fact]
    public async Task SecondPlayerInASectorGetsCreatesAndNoMastership()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await JoinAsync(server, "Host");
        await using var joiner = await JoinAsync(server, "Joiner");
        await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(0x20, 50, 100), 1, 1));
        await host.SendAsync(GameMessage.Create(MessageType.SectorChange, SectorChange(100, 0, [100], []), 1, 1));
        await host.ReceiveUntilAsync(MessageType.SectorMaster);

        await joiner.SendAsync(GameMessage.Create(MessageType.SectorChange, SectorChange(100, 0, [100], []), 2, 2));
        var messages = await joiner.ReceiveUntilAsync(MessageType.SectorChange);
        var create = messages.Single(m => m.Type == WorldCache.CreatePos);
        Assert.Equal(0x20, BinaryPrimitives.ReadInt32LittleEndian(create.Body));
        var echo = messages.Last();
        Assert.Equal(0, echo.Body[0x28]);
        Assert.Equal(0, echo.Body[0x31]);
        Assert.DoesNotContain(await joiner.ReceiveForAsync(TimeSpan.FromMilliseconds(300)), m => m.Type == MessageType.SectorMaster);
    }

    [Fact]
    public async Task LeavingTheSectorItSimulatesHandsItToAPlayerStandingThere()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await JoinAsync(server, "Host");
        await using var joiner = await JoinAsync(server, "Joiner");
        await host.SendAsync(GameMessage.Create(MessageType.SectorChange, SectorChange(100, 0, [100, 101], []), 1, 1));
        await host.ReceiveUntilAsync(MessageType.SectorMaster);
        await joiner.SendAsync(GameMessage.Create(MessageType.SectorChange, SectorChange(101, 0, [100, 101], []), 2, 2));
        Assert.Contains(await joiner.ReceiveUntilAsync(MessageType.SectorMaster), m => m.Type == MessageType.SectorChange);

        // The host walks from 100 into 101, which the joiner simulates; 100 goes to nobody, the joiner stands in 101.
        await host.SendAsync(GameMessage.Create(MessageType.SectorChange, SectorChange(101, 100, [102], [100]), 1, 1));
        var answer = await host.ReceiveUntilAsync(MessageType.SectorMasterLost);
        Assert.Contains(answer, m => m.Type == MessageType.SectorChange);
        Assert.DoesNotContain(await joiner.ReceiveForAsync(TimeSpan.FromMilliseconds(300)), m => m.Type == MessageType.SectorMaster);

        // The joiner walks into 100 (nobody simulates it) and leaves 101 to the host, who stands there.
        await joiner.SendAsync(GameMessage.Create(MessageType.SectorChange, SectorChange(100, 101, [], []), 2, 2));
        Assert.Contains(await joiner.ReceiveUntilAsync(MessageType.SectorMaster), m => m.Type == MessageType.SectorChange);
        await host.ReceiveUntilAsync(MessageType.SectorMaster);
    }

    [Fact]
    public async Task HeroInTheWorldShowsInTheListAndReachesTheOthers()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await JoinAsync(server, "Host");
        await using var joiner = await JoinAsync(server, "Joiner");
        await host.SendAsync(GameMessage.Create(MessageType.HeroInWorld, [], 1, 1));
        await host.ReceiveUntilAsync(MessageType.PlayerList);
        await joiner.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(2, 3, 100), 2, 2));
        await joiner.SendAsync(GameMessage.Create(MessageType.HeroInWorld, [], 2, 2));

        var messages = await host.ReceiveUntilAsync(WorldCache.CreatePos);
        var list = messages.Last(m => m.Type == MessageType.PlayerList);
        Assert.Equal(1, list.Body[834 + 6]);
        Assert.Equal(1, list.Body[2 * 834 + 6]);
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(messages[^1].Body));
    }

    [Fact]
    public async Task LeavingPlayerGetsItsOwnLeaveBack()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await JoinAsync(server, "Host");
        await using var joiner = await JoinAsync(server, "Joiner");
        await joiner.SendAsync(GameMessage.Create(MessageType.HeroInWorld, [], 2, 2));
        await joiner.ReceiveUntilAsync(MessageType.PlayerList);

        await joiner.SendAsync(GameMessage.Create(MessageType.PlayerLeft, BitConverter.GetBytes(0), 2, 2));
        var answer = await joiner.ReceiveUntilAsync(MessageType.PlayerList);
        var left = answer.Single(m => m.Type == MessageType.PlayerLeft);
        Assert.Equal(2, left.Origin);
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(left.Body));
        // Still connected: its record stays, no longer in the world.
        Assert.Equal("Joiner", System.Text.Encoding.Unicode.GetString(answer[^1].Body.Slice(2 * 834 + 0x16, 12)));
        Assert.Equal(0, answer[^1].Body[2 * 834 + 6]);

        var heard = await host.ReceiveUntilAsync(MessageType.PlayerLeft);
        Assert.Equal(2, heard[^1].Origin);
    }

    [Fact]
    public async Task UnloadedSectorMonsterGoesToAPlayerInItsSectorOrIsDestroyed()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await JoinAsync(server, "Host");
        await using var joiner = await JoinAsync(server, "Joiner");
        await host.SendAsync(GameMessage.Create(0x018, BitConverter.GetBytes(100), 1, 1));
        await joiner.SendAsync(GameMessage.Create(0x017, [], 2, 2));
        await joiner.ReceiveUntilAsync(0x017);
        await host.SendAsync(GameMessage.Create(MessageType.SectorChange, SectorChange(100, 0, [100], []), 1, 1));
        await joiner.SendAsync(GameMessage.Create(MessageType.SectorChange, SectorChange(100, 0, [100], []), 2, 2));
        await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(0x20, 50, 100, WorldCache.SectorBound), 1, 1));
        await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(0x21, 50, 300, WorldCache.SectorBound), 1, 1));
        await joiner.ReceiveUntilAsync(WorldCache.CreatePos);

        // The host walks away from sector 100 and drops its monster; the joiner has the sector loaded and gets it.
        await host.SendAsync(GameMessage.Create(MessageType.SectorChange, SectorChange(200, 100, [200], [100]), 1, 1));
        await host.SendAsync(GameMessage.Create(MessageType.ObjectUnloaded, BitConverter.GetBytes(0x20), 1, 1));
        var owner = (await joiner.ReceiveUntilAsync(MessageType.ObjectOwner)).Last();
        Assert.Equal(0x20, BinaryPrimitives.ReadInt32LittleEndian(owner.Body));
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(owner.Body[4..]));

        // Nobody has sector 300 loaded: that one is destroyed, and the joiner, who never had it, doesn't get it there.
        await host.SendAsync(GameMessage.Create(MessageType.ObjectUnloaded, BitConverter.GetBytes(0x21), 1, 1));
        await host.SendAsync(GameMessage.Create(MessageType.TimeSync, new byte[16], 1, 1));
        await host.ReceiveUntilAsync(MessageType.TimeSyncReply);
        await joiner.SendAsync(GameMessage.Create(MessageType.SectorChange, SectorChange(300, 100, [300], []), 2, 2));
        Assert.DoesNotContain(await joiner.ReceiveUntilAsync(MessageType.SectorChange), m => m.Type is WorldCache.CreatePos or WorldCache.UpdatePos);
    }

    [Fact]
    public async Task JoinerGetsTheWorldStateTheHostUploaded()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await JoinAsync(server, "Host");
        await using var joiner = await JoinAsync(server, "Joiner");
        // Uploads with every count 0, but a 0x1B2 with one death record; 0x1B1 always carries its three blocks.
        var deaths = new byte[40 + 68];
        BinaryPrimitives.WriteInt32LittleEndian(deaths.AsSpan(12), 1);
        deaths[40] = 0x42;
        var uploads = new Dictionary<ushort, byte[]>
        {
            [0x1B2] = deaths,
            [0x1B4] = new byte[40],
            [0x1B3] = new byte[40],
            [0x1B1] = new byte[40 + 0x80 + 0x2198 + 0x1800],
        };
        foreach (var (type, body) in uploads)
        {
            await host.SendAsync(GameMessage.Create(type, body, 1, 1));
        }
        var death = new byte[68];
        death[0] = 0x43;
        await host.SendAsync(GameMessage.Create(0x1C2, death, 1, 1));
        // A round trip, so the uploads are in before the joiner asks.
        await host.SendAsync(GameMessage.Create(MessageType.TimeSync, new byte[16], 1, 1));
        await host.ReceiveUntilAsync(MessageType.TimeSyncReply);

        await joiner.SendAsync(GameMessage.Create(MessageType.WorldStateRequest, [], 2, 2));
        var state = (await joiner.ReceiveUntilAsync(0x1B1)).Where(m => m.Type is >= 0x1B1 and <= 0x1B4).ToDictionary(m => (int)m.Type);
        Assert.Equal([0x1B2, 0x1B4, 0x1B3, 0x1B1], state.Keys);
        // 0x1B2: the uploaded death and the one added since, then the region kill table (h7 = 10).
        var answer = state[0x1B2].Body;
        Assert.Equal([2, 10], [BinaryPrimitives.ReadInt32LittleEndian(answer[12..]), BinaryPrimitives.ReadInt32LittleEndian(answer[28..])]);
        Assert.Equal(40 + 2 * 68 + 80, answer.Length);
        Assert.Equal([0x42, 0x43], [answer[40], answer[40 + 68]]);
        Assert.Equal(7500, BinaryPrimitives.ReadInt32LittleEndian(answer[(40 + 2 * 68 + 8)..]));
        // 0x1B4: no sector flags, the 128-byte table.
        Assert.Equal(40 + 128, state[0x1B4].Body.Length);
        Assert.Equal(128, BinaryPrimitives.ReadInt32LittleEndian(state[0x1B4].Body[32..]));
        Assert.Equal(uploads[0x1B1].Length, state[0x1B1].Body.Length);
        Assert.DoesNotContain(await host.ReceiveForAsync(TimeSpan.FromMilliseconds(300)), m => m.Type is >= 0x1B1 and <= 0x1B5);
    }

    [Fact]
    public async Task KillsCountDownTheRegion()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await JoinAsync(server, "Host");
        await host.SendAsync(GameMessage.Create(0x018, BitConverter.GetBytes(100), 1, 1));
        await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(0x20, 50, 100), 1, 1));
        await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(0x21, 50, 100), 1, 1));

        var kill = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(kill, 0x20);
        BinaryPrimitives.WriteInt32LittleEndian(kill.AsSpan(8), 25);
        await host.SendAsync(GameMessage.Create(MessageType.Kill, kill, 1, 1));
        BinaryPrimitives.WriteInt32LittleEndian(kill, 0x21);
        await host.SendAsync(GameMessage.Create(MessageType.Kill, kill, 1, 1));

        await host.ReceiveUntilAsync(MessageType.RegionKills);
        var second = (await host.ReceiveUntilAsync(MessageType.RegionKills)).Last();
        Assert.Equal(6498, BinaryPrimitives.ReadInt32LittleEndian(second.Body));
        Assert.Equal(5, BinaryPrimitives.ReadInt32LittleEndian(second.Body[4..]));
    }

    [Fact]
    public async Task LowRefsAreToppedUp()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await JoinAsync(server, "Host");
        await host.ReceiveUntilAsync(MessageType.RequestRefs);
        await host.SendAsync(GameMessage.Create(MessageType.SectorChange, SectorChange(100, 0, [100], [], freeRefs: 10), 1, 1));
        var refs = (await host.ReceiveUntilAsync(MessageType.RequestRefs)).Last();
        Assert.Equal(1000 * 4, refs.Body.Length);
    }

    [Fact]
    public void ObjectsAreFoundByTheSectorInTheirData()
    {
        var world = new WorldCache();
        var create = CreatePos(0x30, 50, 7);
        // A create without position: the sector comes from the object's own header.
        var plain = new byte[8 + 40];
        create.AsSpan(0, 8).CopyTo(plain);
        create.AsSpan(24).CopyTo(plain.AsSpan(8));
        world.Record(1, WorldCache.Create, plain);

        Assert.Equal([0x30], world.InSector(7));
        var body = world.PositionBody(0x30)!;
        Assert.Equal(24 + 40, body.Length);
        Assert.Equal(1000, BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(8)));
        Assert.Equal(7, BinaryPrimitives.ReadInt32LittleEndian(body.AsSpan(20)));
        Assert.True(world.Knows(0x30, 1));
        Assert.False(world.Knows(0x30, 2));
        world.Forget(1);
        Assert.False(world.Knows(0x30, 1));
    }
}
