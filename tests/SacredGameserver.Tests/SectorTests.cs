using System.Buffers.Binary;
using SacredGameserver.Configuration;
using SacredGameserver.Game;
using SacredGameserver.Protocol.Game;

namespace SacredGameserver.Tests;

public class SectorTests
{
    /// <summary>A 0x16F body whose data starts with the object's own header (0xFEEDF00D ...).</summary>
    private static byte[] CreatePos(int reference, int type, int sector, uint flags = 0)
    {
        var body = new byte[24 + 40];
        var data = body.AsSpan(24);
        BinaryPrimitives.WriteInt32LittleEndian(body, reference);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4), type);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(8), 1000);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(12), 2000);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(20), sector);
        BinaryPrimitives.WriteUInt32LittleEndian(data, 0xFEEDF00D);
        BinaryPrimitives.WriteInt32LittleEndian(data[4..], reference);
        BinaryPrimitives.WriteInt32LittleEndian(data[8..], type);
        BinaryPrimitives.WriteUInt32LittleEndian(data[12..], flags);
        BinaryPrimitives.WriteUInt16LittleEndian(data[16..], (ushort)sector);
        BinaryPrimitives.WriteInt32LittleEndian(data[18..], 1000);
        BinaryPrimitives.WriteInt32LittleEndian(data[22..], 2000);
        return body;
    }

    private static byte[] SectorChange(int current, int previous, int[] entered, int[] left, int freeRefs = 2000)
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

    private static async Task<FakeClient> JoinAsync(TestServer server, string name)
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
        await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(0x21, 50, 100, flags: 2), 1, 1));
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
