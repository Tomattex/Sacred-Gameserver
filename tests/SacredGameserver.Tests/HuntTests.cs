using System.Buffers.Binary;
using SacredGameserver.Configuration;
using SacredGameserver.Game;
using SacredGameserver.Protocol.Game;
using static SacredGameserver.Tests.SectorTests;

namespace SacredGameserver.Tests;

public class HuntTests
{
    private static byte[] Entries(params (uint Type, uint Left)[] entries)
    {
        var body = new byte[entries.Length * 76];
        for (var i = 0; i < entries.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(i * 76), entries[i].Type);
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(i * 76 + 4), entries[i].Left);
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(i * 76 + 8), entries[i].Left);
        }
        return body;
    }

    private static byte[] Kill(int reference)
    {
        var body = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(body, reference);
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(8), 25);
        return body;
    }

    private static uint U32(ReadOnlySpan<byte> body, int offset = 0) => BinaryPrimitives.ReadUInt32LittleEndian(body[offset..]);

    [Fact]
    public async Task HuntedCreatureKillsAreAnnounced()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await JoinAsync(server, "Host");
        await using var joiner = await JoinAsync(server, "Joiner");
        await host.SendAsync(GameMessage.Create(0x018, BitConverter.GetBytes(100), 1, 1));
        await joiner.SendAsync(GameMessage.Create(0x017, [], 2, 2));
        await joiner.ReceiveUntilAsync(0x017);
        await host.SendAsync(GameMessage.Create(MessageType.SectorChange, SectorChange(100, 0, [100], []), 1, 1));
        await joiner.SendAsync(GameMessage.Create(MessageType.SectorChange, SectorChange(100, 0, [100], []), 2, 2));
        await host.SendAsync(GameMessage.Create(HuntLists.SetCreatures, Entries((50, 2), (60, 1)), 1, 1));
        await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(0x20, 50, 100), 1, 1));
        await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(0x21, 50, 100), 1, 1));
        await joiner.ReceiveUntilAsync(HuntLists.SetCreatures);
        await joiner.ReceiveUntilAsync(WorldCache.CreatePos);
        await joiner.ReceiveUntilAsync(WorldCache.CreatePos);

        // One of two: the new list to everyone in the world, 0x19F to everyone near, the killer included.
        await joiner.SendAsync(GameMessage.Create(MessageType.Kill, Kill(0x20), 2, 2));
        var heard = await host.ReceiveUntilAsync(0x19F);
        var list = heard.Last(m => m.Type == HuntLists.SetCreatures);
        Assert.Equal(2 * 76, list.Body.Length);
        Assert.Equal(1u, U32(list.Body, 4));
        Assert.Equal(50u, U32(heard[^1].Body));
        Assert.Equal(2, heard[^1].Origin);
        await joiner.ReceiveUntilAsync(0x19F);

        // The last one: 0x1A1 to the killer, the list without the entry (the last one moved into its place), 0x19E
        // to the others near.
        await joiner.SendAsync(GameMessage.Create(MessageType.Kill, Kill(0x21), 2, 2));
        var killer = await joiner.ReceiveUntilAsync(HuntLists.SetCreatures);
        Assert.Equal(50u, U32(killer.Single(m => m.Type == 0x1A1).Body));
        Assert.Equal(60u, U32(killer[^1].Body));
        Assert.Equal(76, killer[^1].Body.Length);
        var other = (await host.ReceiveUntilAsync(0x19E)).Last();
        Assert.Equal([0x10u, 3u, 0x44DFu], [U32(other.Body), U32(other.Body, 4), U32(other.Body, 8)]);
        Assert.DoesNotContain(await joiner.ReceiveForAsync(TimeSpan.FromMilliseconds(300)), m => m.Type == 0x19E);
    }

    [Fact]
    public void WorldStateCarriesTheCurrentLists()
    {
        // 0x1B1: a header whose dwords 7..9 count the entries of the three lists at its end.
        var head = new byte[64];
        BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(28), 2);
        BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(36), 1);
        var other = new byte[12];
        other[0] = 7;
        byte[] upload = [.. head, .. Entries((50, 3), (60, 1)), .. other];
        var hunt = new HuntLists();
        hunt.ReadWorldState(upload);

        Assert.Equal(HuntResult.Done, hunt.Kill(50 + 10));
        Assert.Equal(HuntResult.Counted, hunt.Kill(50));
        Assert.Equal(HuntResult.NotHunted, hunt.Kill(70));
        hunt.Set(HuntLists.SetItems, Entries((80, 5)));

        var written = hunt.WriteWorldState(upload);
        Assert.Equal(64 + 76 + 76 + 12, written.Length);
        Assert.Equal([1u, 1u, 1u], [U32(written, 28), U32(written, 32), U32(written, 36)]);
        Assert.Equal(2u, U32(written, 64 + 4));
        Assert.Equal(80u, U32(written, 64 + 76));
        Assert.Equal(7, written[^12]);
    }
}
