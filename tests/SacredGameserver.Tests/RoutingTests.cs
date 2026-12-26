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
    internal static async Task<FakeClient> EnterAsync(TestServer server, int slot, int sector)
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

    /// <summary>The player's hero enters the world: its create, then 0x00F, which every player hears of.</summary>
    private static async Task HeroAsync(FakeClient client, int slot, int x = 1000)
    {
        await client.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(slot, 3, 100, x: x), slot, slot));
        await client.SendAsync(GameMessage.Create(MessageType.HeroInWorld, [], slot, slot));
        // Not the player list: another player's arrival sends one too.
        await client.SendAsync(GameMessage.Create(MessageType.TimeSync, new byte[16], slot, slot));
        await client.ReceiveUntilAsync(MessageType.TimeSyncReply);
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
    public async Task PlayersFarFromAMovingHeroGetItOnceASecond()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await EnterAsync(server, 1, 100);
        await using var near = await EnterAsync(server, 2, 100);
        await using var far = await EnterAsync(server, 3, 300);
        await HeroAsync(near, 2);
        await HeroAsync(far, 3);
        await HeroAsync(host, 1);
        await far.ReceiveUntilAsync(WorldCache.CreatePos);

        await host.SendAsync(GameMessage.Create(0x163, MoveUpdate(1, 100), 1, 1));
        await host.SendAsync(GameMessage.Create(0x163, MoveUpdate(1, 100), 1, 1));
        var hero = (await far.ReceiveUntilAsync(WorldCache.UpdatePos)).Last();
        Assert.Equal(0, hero.Origin);
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(hero.Body));
        Assert.Equal(5000, BinaryPrimitives.ReadInt32LittleEndian(hero.Body[8..]));
        var nearby = await near.ReceiveForAsync(TimeSpan.FromMilliseconds(1300));
        Assert.Equal(2, nearby.Count(m => m.Type == 0x163));
        Assert.DoesNotContain(nearby, m => m.Type == WorldCache.UpdatePos);
        Assert.DoesNotContain(await far.ReceiveForAsync(TimeSpan.FromMilliseconds(1300)), m => m.Type is 0x163 or WorldCache.UpdatePos);
    }

    [Fact]
    public async Task PlayersFarFromARiderGetTheMountToo()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await EnterAsync(server, 1, 100);
        await using var far = await EnterAsync(server, 2, 300);
        await HeroAsync(far, 2);
        static byte[] Creature(int reference, int type)
        {
            var body = new byte[24 + 533];
            WorldCacheTests.CreatureData(reference, type).CopyTo(body, 24);
            BinaryPrimitives.WriteInt32LittleEndian(body, reference);
            BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4), type);
            BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(20), 100);
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(24 + 16), 100);
            return body;
        }
        await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, Creature(1, 3), 1, 1));
        await host.SendAsync(GameMessage.Create(MessageType.HeroInWorld, [], 1, 1));
        await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, Creature(0x20, 201), 1, 1));
        await host.SendAsync(GameMessage.Create(0x160, [1, 0, 0, 0, 0x20, 0, 0, 0], 1, 1));
        await far.ReceiveUntilAsync(0x160);

        // The horse moves, and its rider with it.
        await host.SendAsync(GameMessage.Create(0x162, [.. BitConverter.GetBytes(0x20), .. MoveUpdate(0x20, 100)[8..24], .. new byte[8]], 1, 1));
        var moved = (await far.ReceiveUntilAsync(WorldCache.UpdatePos)).Last();
        var mount = (await far.ReceiveUntilAsync(WorldCache.UpdatePos)).Last();
        Assert.Equal([1, 0x20], new[] { moved, mount }.Select(m => BinaryPrimitives.ReadInt32LittleEndian(m.Body)));
        Assert.All(new[] { moved, mount }, m => Assert.Equal((0, 5000), (m.Origin, BinaryPrimitives.ReadInt32LittleEndian(m.Body[8..]))));
        // The rider is out of the world, carried.
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(moved.Body[(24 + 12)..]) & 2);

        // Loading the sector gets others both, the rider itself not its own mount: its client would make up another.
        static IEnumerable<int> Refs(List<GameMessage> messages) => messages
            .Where(m => m.Type is WorldCache.UpdatePos or WorldCache.Update).Select(m => BinaryPrimitives.ReadInt32LittleEndian(m.Body));
        await far.SendAsync(GameMessage.Create(MessageType.SectorChange, SectorChange(100, 300, [100], []), 2, 2));
        Assert.Equal([1, 0x20], Refs(await far.ReceiveUntilAsync(MessageType.SectorChange)));
        await host.SendAsync(GameMessage.Create(MessageType.SectorChange, SectorChange(100, 0, [100], []), 1, 1));
        Assert.Equal([2], Refs(await host.ReceiveUntilAsync(MessageType.SectorChange)));
    }

    [Fact]
    public async Task OthersHearWhenACreatureTurnsAlert()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await EnterAsync(server, 1, 100);
        await using var joiner = await EnterAsync(server, 2, 300);
        var hero = new byte[8 + 533];
        WorldCacheTests.CreatureData(1, 3).CopyTo(hero, 8);
        hero[0] = 1;
        hero[4] = 3;
        await host.SendAsync(GameMessage.Create(WorldCache.Create, hero, 1, 1));
        static byte[] Spotted(int flags) => [1, 0, 0, 0, .. BitConverter.GetBytes(flags)];

        await host.SendAsync(GameMessage.Create(0x17F, Spotted(0x8040), 1, 1));
        var state = (await joiner.ReceiveUntilAsync(0x119)).Last();
        Assert.Equal(0, state.Origin);
        Assert.Equal([1, 0, 0, 0, 0, 0x80, 0, 0], state.Body.ToArray());

        // Only a change of that flag is told, and never to the sender.
        await host.SendAsync(GameMessage.Create(0x17F, Spotted(0x8000), 1, 1));
        Assert.DoesNotContain(await joiner.ReceiveForAsync(Quiet), m => m.Type is 0x119 or 0x17F);
        Assert.DoesNotContain(await host.ReceiveForAsync(Quiet), m => m.Type == 0x119);
        await host.SendAsync(GameMessage.Create(0x17F, Spotted(0), 1, 1));
        Assert.Equal(new byte[4], (await joiner.ReceiveUntilAsync(0x119)).Last().Body[4..].ToArray());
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
    public async Task PickingUpCountsQuestItemsAndTellsThePlayersThatHaveTheItem()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await EnterAsync(server, 1, 100);
        await using var joiner = await EnterAsync(server, 2, 100);
        await HeroAsync(host, 1);
        await HeroAsync(joiner, 2);
        foreach (var item in new[] { 0x40, 0x41, 0x42 })
        {
            await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(item, item == 0x42 ? 1700 : 1757, 100), 1, 1));
        }
        var hunt = new byte[76];
        BinaryPrimitives.WriteInt32LittleEndian(hunt, 1757);
        BinaryPrimitives.WriteInt32LittleEndian(hunt.AsSpan(4), 2);
        await host.SendAsync(GameMessage.Create(HuntLists.SetItems, hunt, 1, 1));
        await host.ReceiveUntilAsync(WorldCache.CreatePos);
        await joiner.ReceiveUntilAsync(HuntLists.SetItems);

        // One of two: the picker owns the item now, both hear the count, the host that the item is gone.
        await joiner.SendAsync(GameMessage.Create(0x141, BitConverter.GetBytes(0x40), 2, 2));
        var picker = await joiner.ReceiveUntilAsync(0x1A0);
        Assert.Equal(
            [MessageType.ObjectOwner, (ushort)0x1A2, HuntLists.SetItems, (ushort)0x1A0],
            picker.Select(m => m.Type).Where(t => t is 0x171 or 0x1A2 or 0x1D4 or 0x1A0 or 0x142 or 0x143));
        var other = await host.ReceiveUntilAsync(0x142);
        Assert.Equal([0x141, 0x171, 0x1D4, 0x1A0, 0x142],
            other.Select(m => (int)m.Type).Where(t => t is 0x141 or 0x171 or 0x1A2 or 0x1D4 or 0x1A0 or 0x142));
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(other.Single(m => m.Type == 0x1D4).Body[4..]));

        // Already carried: everyone that has it is told, the picker too.
        await host.SendAsync(GameMessage.Create(0x141, BitConverter.GetBytes(0x40), 1, 1));
        await host.ReceiveUntilAsync(0x142);
        await joiner.ReceiveUntilAsync(0x142);

        // The last one: the list is empty and the others nearby get the text.
        await host.SendAsync(GameMessage.Create(0x141, BitConverter.GetBytes(0x41), 1, 1));
        var last = await host.ReceiveUntilAsync(HuntLists.SetItems);
        Assert.Contains(last, m => m.Type == 0x1A3);
        Assert.Equal(0, last[^1].Body.Length);
        Assert.Contains(await joiner.ReceiveUntilAsync(0x142), m => m.Type == 0x19E);

        // Not a quest item: only the picker's confirmation.
        await host.SendAsync(GameMessage.Create(0x141, BitConverter.GetBytes(0x42), 1, 1));
        await host.ReceiveUntilAsync(0x143);
    }

    [Fact]
    public async Task CreaturesGoToThePlayersNearThem()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await EnterAsync(server, 1, 100);
        await using var joiner = await EnterAsync(server, 2, 100);
        await HeroAsync(host, 1, x: 10000);
        await HeroAsync(joiner, 2, x: 1200);
        foreach (var (creature, x) in new[] { (0x20, 1000), (0x21, 9500), (0x22, 1000) })
        {
            await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(creature, 50, 100, x: x), 1, 1));
        }
        await joiner.ReceiveUntilAsync(WorldCache.CreatePos);
        await joiner.ReceiveUntilAsync(WorldCache.CreatePos);
        await joiner.ReceiveUntilAsync(WorldCache.CreatePos);

        // 0x20 is 9000 from its owner's hero and seen at 1000: the joiner takes it; 0x21 stays by the host's hero.
        var spotted = new byte[8 + 16];
        BinaryPrimitives.WriteInt32LittleEndian(spotted, 2);
        BinaryPrimitives.WriteInt32LittleEndian(spotted.AsSpan(8), 0x20);
        BinaryPrimitives.WriteInt32LittleEndian(spotted.AsSpan(12), 1000);
        BinaryPrimitives.WriteInt32LittleEndian(spotted.AsSpan(16), 0x21);
        BinaryPrimitives.WriteInt32LittleEndian(spotted.AsSpan(20), 1000);
        await joiner.SendAsync(GameMessage.Create(0x17F, spotted, 2, 2));
        var owner = (await host.ReceiveUntilAsync(MessageType.ObjectOwner)).Last();
        Assert.Equal([0x20, 2], [BinaryPrimitives.ReadInt32LittleEndian(owner.Body), BinaryPrimitives.ReadInt32LittleEndian(owner.Body[4..])]);
        Assert.DoesNotContain(await host.ReceiveForAsync(TimeSpan.FromMilliseconds(300)), m => m.Type == MessageType.ObjectOwner);
        await joiner.ReceiveUntilAsync(MessageType.ObjectOwner);

        // 0x22 hits the joiner's hero, which is much nearer than the host's: the joiner simulates the fight.
        var damage = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(damage, 2);
        BinaryPrimitives.WriteInt32LittleEndian(damage.AsSpan(12), 0x22);
        await host.SendAsync(GameMessage.Create(0x17A, damage, 1, 1));
        var taken = (await joiner.ReceiveUntilAsync(MessageType.ObjectOwner)).Last();
        Assert.Equal(0x22, BinaryPrimitives.ReadInt32LittleEndian(taken.Body));
        await joiner.ReceiveUntilAsync(0x17A);
    }

    [Fact]
    public async Task DeathsReachTheOtherPlayers()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await EnterAsync(server, 1, 100);
        await using var near = await EnterAsync(server, 2, 100);
        await using var far = await EnterAsync(server, 3, 300);
        await HeroAsync(host, 1);
        await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(0x20, 50, 100), 1, 1));
        await near.ReceiveUntilAsync(WorldCache.CreatePos);
        static byte[] Kill(int victim, int killer, int area) =>
            [.. BitConverter.GetBytes(victim), .. BitConverter.GetBytes(killer), .. BitConverter.GetBytes(area)];

        // A creature's: those around it. The kill counter goes to everyone.
        await host.SendAsync(GameMessage.Create(MessageType.Kill, Kill(0x20, 2, 1), 1, 1));
        var death = (await near.ReceiveUntilAsync(MessageType.Kill)).Last();
        Assert.Equal(1, death.Origin);
        Assert.Equal(Kill(0x20, 2, 1), death.Body);
        await far.ReceiveUntilAsync(MessageType.RegionKills);

        // One of something that doesn't exist: nobody. A hero's: everyone in the world.
        await host.SendAsync(GameMessage.Create(MessageType.Kill, Kill(0x999, 2, 1), 1, 1));
        await host.SendAsync(GameMessage.Create(MessageType.Kill, Kill(1, 2, 51), 1, 1));
        foreach (var client in new[] { near, far })
        {
            var heard = await client.ReceiveUntilAsync(MessageType.Kill);
            Assert.Equal(Kill(1, 2, 51), Assert.Single(heard, m => m.Type == MessageType.Kill).Body);
        }
    }

    [Fact]
    public async Task WhatACreatureDropsIsThereForWhoeverComesLater()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await EnterAsync(server, 1, 100);
        await using var near = await EnterAsync(server, 2, 100);
        await using var far = await EnterAsync(server, 3, 300);
        await host.SendAsync(GameMessage.Create(WorldCache.Create, WorldCacheTests.Item(0x40, 1712, 0x402, owner: 1, holder: 0), 1, 1));
        await near.ReceiveUntilAsync(WorldCache.Create);
        await far.ReceiveUntilAsync(WorldCache.Create);

        // The item leaves its creature at (5000, 6000) and lands a little further: those around see it.
        var fly = new byte[76];
        BinaryPrimitives.WriteInt32LittleEndian(fly, 0x40);
        BinaryPrimitives.WriteInt32LittleEndian(fly.AsSpan(16), 5000);
        BinaryPrimitives.WriteInt32LittleEndian(fly.AsSpan(20), 6000);
        BinaryPrimitives.WriteInt32LittleEndian(fly.AsSpan(28), 100);
        var land = new byte[24];
        BinaryPrimitives.WriteInt32LittleEndian(land, 0x40);
        BinaryPrimitives.WriteInt32LittleEndian(land.AsSpan(4), 5014);
        BinaryPrimitives.WriteInt32LittleEndian(land.AsSpan(8), 6003);
        BinaryPrimitives.WriteInt32LittleEndian(land.AsSpan(16), 100);
        await host.SendAsync(GameMessage.Create(0x13C, fly, 1, 1));
        await host.SendAsync(GameMessage.Create(0x146, land, 1, 1));
        Assert.Contains(await near.ReceiveUntilAsync(0x146), m => m.Type == 0x13C);
        Assert.DoesNotContain(await far.ReceiveForAsync(Quiet), m => m.Type is 0x13C or 0x146);

        // The third player gets there later.
        await far.SendAsync(GameMessage.Create(MessageType.SectorChange, SectorChange(100, 300, [100], [300]), 3, 3));
        var item = Assert.Single(await far.ReceiveUntilAsync(MessageType.SectorChange),
            m => (WorldCache.IsCreate(m.Type) || WorldCache.IsUpdate(m.Type)) && BinaryPrimitives.ReadInt32LittleEndian(m.Body) == 0x40);
        Assert.Equal(5014, BinaryPrimitives.ReadInt32LittleEndian(item.Body[8..]));
        Assert.Equal(6003, BinaryPrimitives.ReadInt32LittleEndian(item.Body[12..]));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(item.Body[(24 + 12)..]) & WorldCache.Ethereal);
    }

    [Fact]
    public async Task OnlyTheOwnerDestroysAndAWornItemCostsTheWearer()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await EnterAsync(server, 1, 100);
        await using var joiner = await EnterAsync(server, 2, 100);
        await HeroAsync(host, 1);
        await HeroAsync(joiner, 2);
        foreach (var item in new[] { 0x40, 0x41 })
        {
            await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(item, 1757, 100), 1, 1));
        }
        await joiner.ReceiveUntilAsync(WorldCache.CreatePos);
        await joiner.ReceiveUntilAsync(WorldCache.CreatePos);

        // Not the joiner's: it only drops it. The host's: the joiner, which has it no more, isn't told either.
        await joiner.SendAsync(GameMessage.Create(WorldCache.DestroyExit, BitConverter.GetBytes(0x40), 2, 2));
        Assert.DoesNotContain(await host.ReceiveForAsync(Quiet), m => m.Type == WorldCache.DestroyExit);
        await host.SendAsync(GameMessage.Create(WorldCache.DestroyExit, BitConverter.GetBytes(0x40), 1, 1));
        Assert.DoesNotContain(await joiner.ReceiveForAsync(Quiet), m => m.Type == WorldCache.DestroyExit);

        // The host wears 0x41 and destroys it: kicked with reason 14.
        var equip = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(equip, 1);
        BinaryPrimitives.WriteInt32LittleEndian(equip.AsSpan(4), 3);
        BinaryPrimitives.WriteInt32LittleEndian(equip.AsSpan(8), 0x41);
        await host.SendAsync(GameMessage.Create(0x11E, equip, 1, 1));
        await host.SendAsync(GameMessage.Create(WorldCache.DestroyExit, BitConverter.GetBytes(0x41), 1, 1));
        var kick = (await host.ReceiveUntilAsync(MessageType.Kick)).Last();
        Assert.Equal(14, BinaryPrimitives.ReadInt32LittleEndian(kick.Body));
    }

    [Fact]
    public async Task ALeavingPlayersObjectsAreDestroyedOrGoToTheHost()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await EnterAsync(server, 1, 100);
        await using var joiner = await EnterAsync(server, 2, 100);
        await joiner.SendAsync(GameMessage.Create(MessageType.SectorChange, SectorChange(100, 0, [300], []), 2, 2));
        await joiner.ReceiveUntilAsync(MessageType.SectorChange);
        await HeroAsync(host, 1);
        await HeroAsync(joiner, 2);
        // Worn, in the inventory, bound to a sector only the joiner has (the host never gets that one), bound to one
        // the host has too.
        await joiner.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(0x50, 1757, 100), 2, 2));
        await joiner.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(0x51, 1757, 100), 2, 2));
        await joiner.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(0x52, 50, 300, WorldCache.SectorBound), 2, 2));
        await joiner.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(0x53, 50, 100, WorldCache.SectorBound), 2, 2));
        var equip = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(equip, 2);
        BinaryPrimitives.WriteInt32LittleEndian(equip.AsSpan(8), 0x50);
        await joiner.SendAsync(GameMessage.Create(0x11E, equip, 2, 2));
        var setItem = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(setItem, 0x51);
        BinaryPrimitives.WriteInt32LittleEndian(setItem.AsSpan(8), 2);
        await joiner.SendAsync(GameMessage.Create(0x13F, setItem, 2, 2));
        await host.ReceiveUntilAsync(0x11E);

        await joiner.SendAsync(GameMessage.Create(MessageType.PlayerLeft, new byte[4], 2, 2));
        var told = (await host.ReceiveUntilAsync(MessageType.PlayerLeft))
            .Where(m => m.Type is 0x166 or 0x167 or 0x171 or 0x150)
            .Select(m => $"{m.Type:X3} {BinaryPrimitives.ReadInt32LittleEndian(m.Body):X}");
        Assert.Equal(["167 50", "166 2", "167 51", "171 53", "150 0"], told);
    }

    [Fact]
    public async Task TheBatterTakesTheBatAndTheBall()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await EnterAsync(server, 1, 100);
        await using var joiner = await EnterAsync(server, 2, 100);
        await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(0x70, 1800, 100), 1, 1));
        await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(0x71, 1801, 100), 1, 1));
        await joiner.ReceiveUntilAsync(WorldCache.CreatePos);
        await joiner.ReceiveUntilAsync(WorldCache.CreatePos);

        byte[] batter = [.. BitConverter.GetBytes(0x70), .. BitConverter.GetBytes(2), .. BitConverter.GetBytes(0x71)];
        await joiner.SendAsync(GameMessage.Create(0x1A4, batter, 2, 2));
        var told = await host.ReceiveUntilAsync(0x1A4);
        Assert.Equal([0x70, 0x71],
            told.Where(m => m.Type == MessageType.ObjectOwner).Select(m => BinaryPrimitives.ReadInt32LittleEndian(m.Body)));

        // The same batter again: no owner changes.
        await joiner.SendAsync(GameMessage.Create(0x1A4, batter, 2, 2));
        Assert.DoesNotContain(await host.ReceiveUntilAsync(0x1A4), m => m.Type == MessageType.ObjectOwner);
    }

    [Fact]
    public async Task ThePlayerListShowsTheHerosType()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await EnterAsync(server, 1, 100);
        await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(1, 8, 100), 1, 1));
        await host.SendAsync(GameMessage.Create(MessageType.HeroInWorld, [], 1, 1));
        var list = (await host.ReceiveUntilAsync(MessageType.PlayerList)).Last();
        Assert.Equal(8, list.Body[834 + 4]);
        Assert.Equal(1, list.Body[834 + 6]);
    }

    [Fact]
    public async Task MercenariesChangeMastersAndOutliveTheirHero()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await EnterAsync(server, 1, 100);
        await using var joiner = await EnterAsync(server, 2, 100);
        await HeroAsync(host, 1);
        await HeroAsync(joiner, 2);
        // Loading the sector gets the joiner the host's hero.
        await joiner.SendAsync(GameMessage.Create(MessageType.SectorChange, SectorChange(100, 0, [100], []), 2, 2));
        await joiner.ReceiveUntilAsync(MessageType.SectorChange);
        foreach (var creature in new[] { 0x60, 0x61, 0x62 })
        {
            await joiner.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(creature, 50, 100), 2, 2));
        }
        static byte[] Hire(int master, int creature, int active) =>
            [.. BitConverter.GetBytes(master), .. BitConverter.GetBytes(creature), .. BitConverter.GetBytes(active)];
        await joiner.SendAsync(GameMessage.Create(0x12F, Hire(2, 0x60, 1), 2, 2));
        await joiner.SendAsync(GameMessage.Create(0x12F, Hire(2, 0x61, 1), 2, 2));
        await joiner.SendAsync(GameMessage.Create(0x12F, Hire(2, 0x62, 0), 2, 2));
        await host.ReceiveUntilAsync(0x12F);
        await host.ReceiveUntilAsync(0x12F);
        await host.ReceiveUntilAsync(0x12F);

        // The host hires the joiner's mercenary: the joiner is told it lost it.
        await host.SendAsync(GameMessage.Create(0x12F, Hire(1, 0x60, 1), 1, 1));
        var lost = (await joiner.ReceiveUntilAsync(0x12E)).Last();
        Assert.Equal(0, lost.Origin);
        Assert.Equal(0x60, BinaryPrimitives.ReadInt32LittleEndian(lost.Body[4..]));
        await joiner.ReceiveUntilAsync(0x12F);

        // The joiner leaves: its active mercenary goes to the host's hero, the inactive one, which took the place of the one
        // lost in its list, is destroyed.
        await joiner.SendAsync(GameMessage.Create(MessageType.PlayerLeft, new byte[4], 2, 2));
        var told = (await host.ReceiveUntilAsync(MessageType.PlayerLeft))
            .Where(m => m.Type is 0x12F or 0x166 or 0x167)
            .Select(m => $"{m.Type:X3} {Convert.ToHexString(m.Body[..Math.Min(m.Body.Length, 8)])}");
        Assert.Equal(["167 62000000", "12F 0100000061000000", "166 02000000"], told);
    }

    [Fact]
    public async Task OnlyTheOwnerUpdatesAnItemAndASecondCreateIsDropped()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await EnterAsync(server, 1, 100);
        await using var joiner = await EnterAsync(server, 2, 100);
        await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(0x40, 1757, 100), 1, 1));
        await joiner.ReceiveUntilAsync(WorldCache.CreatePos);

        // The joiner is told it has no such item and gets the server's copy; the host hears nothing.
        await joiner.SendAsync(GameMessage.Create(WorldCache.UpdatePos, CreatePos(0x40, 1757, 100, x: 7777), 2, 2));
        var answer = await joiner.ReceiveUntilAsync(WorldCache.CreatePos);
        Assert.Contains(answer, m => m.Type == WorldCache.DestroyExit);
        Assert.Equal(1000, BinaryPrimitives.ReadInt32LittleEndian(answer[^1].Body[8..]));
        // Nor does a create of an object that exists change it.
        await joiner.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(0x40, 1757, 100, x: 7777), 2, 2));
        Assert.DoesNotContain(await host.ReceiveForAsync(Quiet), m => WorldCache.IsCreate(m.Type) || WorldCache.IsUpdate(m.Type));

        await host.SendAsync(GameMessage.Create(WorldCache.UpdatePos, CreatePos(0x40, 1757, 100, x: 8888), 1, 1));
        Assert.Equal(8888, BinaryPrimitives.ReadInt32LittleEndian((await joiner.ReceiveUntilAsync(WorldCache.UpdatePos))[^1].Body[8..]));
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
    public async Task OnlySlotOneBecomesHostOnJoining()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions { FirstContactTimeout = TimeSpan.FromSeconds(1) });
        // The first to connect has slot 1, whoever speaks first.
        await using var first = await FakeClient.ConnectAsync(server.Port);
        await Task.Delay(100);
        await using var second = await JoinAsync(server, "Second");
        await first.SendAsync(GameMessage.Create(MessageType.FirstContact, FakeClient.FirstContactBody("First"), 0, 0));
        var welcome = (await first.ReceiveUntilAsync(MessageType.Welcome)).Last();
        Assert.Equal([1, 1], welcome.Body[..2].ToArray());
        await second.ReceiveUntilAsync(MessageType.PlayerJoined);
        Assert.Equal([0, 0], (await PlayerListAsync(second)).AsSpan(2 * 834 + 6, 2).ToArray());

        // The host leaves the room: nobody could build the world, so the others are thrown out (reason 0x10).
        await first.SendAsync(GameMessage.Create(MessageType.PlayerLeft, new byte[4], 1, 1));
        var kicked = (await second.ReceiveUntilAsync(MessageType.Kick)).Last();
        Assert.Equal(0x10, BinaryPrimitives.ReadInt32LittleEndian(kicked.Body));
        var told = (await first.ReceiveUntilAsync(MessageType.PlayerLeft)).Concat(await first.ReceiveForAsync(Quiet))
            .Where(m => m.Type == MessageType.PlayerLeft).Select(m => ((int)m.Origin, BinaryPrimitives.ReadInt32LittleEndian(m.Body)));
        Assert.Equal([(2, 0x10), (1, 0)], told);
        await first.DisposeAsync();
        await second.DisposeAsync();
        await Task.Delay(200);

        // A connection that never says anything doesn't keep the others waiting for a host forever.
        await using var silent = await FakeClient.ConnectAsync(server.Port);
        await Task.Delay(100);
        await using var waiting = await JoinAsync(server, "Waiting");
        await waiting.ReceiveUntilAsync(MessageType.Kick);
        await Task.Delay(100);
        await using var next = await FakeClient.ConnectAsync(server.Port);
        await next.SendAsync(GameMessage.Create(MessageType.FirstContact, FakeClient.FirstContactBody("Next"), 0, 0));
        Assert.Equal([1, 1], (await next.ReceiveUntilAsync(MessageType.Welcome)).Last().Body[..2].ToArray());
    }

    private static async Task<byte[]> PlayerListAsync(FakeClient client)
    {
        await client.SendAsync(GameMessage.Create(0x021, BitConverter.GetBytes(1), 2, 2));
        return (await client.ReceiveUntilAsync(MessageType.PlayerList)).Last().Body.ToArray();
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
