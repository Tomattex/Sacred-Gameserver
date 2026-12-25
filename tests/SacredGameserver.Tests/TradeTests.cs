using System.Buffers.Binary;
using SacredGameserver.Configuration;
using SacredGameserver.Protocol.Game;
using static SacredGameserver.Tests.SectorTests;

namespace SacredGameserver.Tests;

public class TradeTests
{
    private static byte[] Step(int slot, uint step, params int[] rest)
    {
        var body = new byte[8 + rest.Length * 4];
        BinaryPrimitives.WriteInt32LittleEndian(body, slot);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4), step);
        for (var i = 0; i < rest.Length; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(8 + i * 4), rest[i]);
        }
        return body;
    }

    private static async Task<GameMessage> NextTradeAsync(FakeClient client, uint step)
    {
        while (true)
        {
            var m = (await client.ReceiveUntilAsync(0x198)).Last();
            if (BinaryPrimitives.ReadUInt32LittleEndian(m.Body[4..]) == step)
            {
                // A client drops a trade message whose origin isn't the slot it starts with.
                Assert.Equal(BinaryPrimitives.ReadInt32LittleEndian(m.Body), m.Origin);
                return m;
            }
        }
    }

    private static async Task<(TestServer, FakeClient, FakeClient)> InWorldAsync()
    {
        var server = await TestServer.StartAsync(new ServerOptions());
        var host = await JoinAsync(server, "Host");
        var joiner = await JoinAsync(server, "Joiner");
        await host.SendAsync(GameMessage.Create(0x018, BitConverter.GetBytes(100), 1, 1));
        await joiner.SendAsync(GameMessage.Create(0x017, [], 2, 2));
        await joiner.ReceiveUntilAsync(0x017);
        return (server, host, joiner);
    }

    [Fact]
    public async Task ATradeRunsToItsResult()
    {
        var (server, host, joiner) = await InWorldAsync();
        await using var _ = server;
        await using var h = host;
        await using var j = joiner;

        await host.SendAsync(GameMessage.Create(0x198, Step(2, 0x20), 1, 1));
        Assert.Equal(1, (await NextTradeAsync(joiner, 0x20)).Origin);
        await joiner.SendAsync(GameMessage.Create(0x198, Step(1, 0x21), 2, 2));
        await NextTradeAsync(host, 0x25);
        await NextTradeAsync(joiner, 0x25);

        // The host offers one item with its trade grid, the joiner 100 gold.
        await host.SendAsync(GameMessage.Create(0x198, Step(2, 0x26, 1, 0x50, 0x77), 1, 1));
        await NextTradeAsync(host, 0x2A);
        await NextTradeAsync(joiner, 0x2B);
        var offer = await NextTradeAsync(joiner, 0x26);
        Assert.Equal(0x50, BinaryPrimitives.ReadInt32LittleEndian(offer.Body[12..]));
        await joiner.SendAsync(GameMessage.Create(0x198, Step(1, 0x27, 100), 2, 2));
        await NextTradeAsync(host, 0x27);

        await host.SendAsync(GameMessage.Create(0x198, Step(2, 0x28), 1, 1));
        await NextTradeAsync(host, 0x29);
        await NextTradeAsync(joiner, 0x28);
        await joiner.SendAsync(GameMessage.Create(0x198, Step(1, 0x28), 2, 2));
        await NextTradeAsync(joiner, 0x29);

        var toJoiner = await NextTradeAsync(joiner, 0x2F);
        Assert.Equal(0x1C0, toJoiner.Body.Length);
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(toJoiner.Body[8..]));
        Assert.Equal(100, BinaryPrimitives.ReadInt32LittleEndian(toJoiner.Body[12..]));
        Assert.Equal(0x77, BinaryPrimitives.ReadInt32LittleEndian(toJoiner.Body[16..]));
        var toHost = await NextTradeAsync(host, 0x2F);
        Assert.Equal(100, BinaryPrimitives.ReadInt32LittleEndian(toHost.Body[8..]));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(toHost.Body[12..]));

        // Done: a new request goes through again.
        await host.SendAsync(GameMessage.Create(0x198, Step(2, 0x20), 1, 1));
        await NextTradeAsync(joiner, 0x20);
    }

    [Fact]
    public async Task AnOfferThatDoesNotFitSaysSo()
    {
        var (server, host, joiner) = await InWorldAsync();
        await using var _ = server;
        await using var h = host;
        await using var j = joiner;
        // Swords of 2 x 4 cells: 20 fill the joiner's 20 x 8 grid.
        var items = Enumerable.Range(0x100, 21).ToArray();
        foreach (var item in items)
        {
            await host.SendAsync(GameMessage.Create(0x16E, Carried(item, 1779), 1, 1));
        }
        await host.SendAsync(GameMessage.Create(0x198, Step(2, 0x20), 1, 1));
        await NextTradeAsync(joiner, 0x20);
        await joiner.SendAsync(GameMessage.Create(0x198, Step(1, 0x21), 2, 2));
        await NextTradeAsync(host, 0x25);

        await host.SendAsync(GameMessage.Create(0x198, Step(2, 0x26, [21, .. items]), 1, 1));
        await NextTradeAsync(host, 0x2C);
        await NextTradeAsync(joiner, 0x2D);
        await host.SendAsync(GameMessage.Create(0x198, Step(2, 0x26, [20, .. items[..20]]), 1, 1));
        await NextTradeAsync(host, 0x2A);
        await NextTradeAsync(joiner, 0x2B);

        // The joiner puts one of its own in the first cell and asks again.
        await joiner.SendAsync(GameMessage.Create(0x16E, Carried(0x200, 1757), 2, 2));
        await joiner.SendAsync(GameMessage.Create(0x13F, [.. BitConverter.GetBytes(0x200), .. new byte[4], .. BitConverter.GetBytes(2)], 2, 2));
        await joiner.SendAsync(GameMessage.Create(0x198, Step(1, 0x2E), 2, 2));
        await NextTradeAsync(joiner, 0x2D);
        await NextTradeAsync(host, 0x2C);
        await joiner.SendAsync(GameMessage.Create(0x13E, [.. BitConverter.GetBytes(0x200), .. new byte[4], .. BitConverter.GetBytes(2)], 2, 2));
        await joiner.SendAsync(GameMessage.Create(0x198, Step(1, 0x2E), 2, 2));
        await NextTradeAsync(joiner, 0x2B);
        await NextTradeAsync(host, 0x2A);
    }

    [Fact]
    public async Task AnInvalidPartnerOrALeavingOneClosesTheTrade()
    {
        var (server, host, joiner) = await InWorldAsync();
        await using var _ = server;
        await using var h = host;

        await host.SendAsync(GameMessage.Create(0x198, Step(5, 0x20), 1, 1));
        Assert.Equal(5, (await NextTradeAsync(host, 0x31)).Origin);

        await host.SendAsync(GameMessage.Create(0x198, Step(2, 0x20), 1, 1));
        await NextTradeAsync(joiner, 0x20);
        await joiner.SendAsync(GameMessage.Create(0x198, Step(1, 0x21), 2, 2));
        await NextTradeAsync(host, 0x25);
        await joiner.DisposeAsync();
        Assert.Equal(2, (await NextTradeAsync(host, 0x31)).Origin);
    }
}
