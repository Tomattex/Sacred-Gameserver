using System.Buffers.Binary;
using SacredGameserver.Configuration;
using SacredGameserver.Game;
using SacredGameserver.Protocol.Game;
using static SacredGameserver.Tests.SectorTests;

namespace SacredGameserver.Tests;

public class PartyTests
{
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(300);

    [Fact]
    public void TheFirstMemberLeadsAndHandsOverWhenLeaving()
    {
        var parties = new Parties();
        Assert.True(parties.Join(3, 5));
        Assert.True(parties.Join(1, 5));
        Assert.True(parties.Join(7, 5));
        Assert.False(parties.SameParty(3, 2));
        Assert.True(parties.SameParty(3, 7));

        var info = new byte[Parties.InfoSize];
        parties.Write(info, 3);
        Assert.Equal(0x80000005u, BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(2 * 4)));
        Assert.Equal(5u, BinaryPrimitives.ReadUInt32LittleEndian(info));

        parties.Leave(3);
        parties.Write(info, 1);
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(2 * 4)));
        Assert.Equal(0x80000005u, BinaryPrimitives.ReadUInt32LittleEndian(info));

        parties.Leave(7);
        Assert.False(parties.SameParty(1, 1));
    }

    [Fact]
    public void ATeamTakesEightAndInvitationsAreKeptBothWays()
    {
        var parties = new Parties();
        for (var slot = 1; slot <= 8; slot++)
        {
            Assert.True(parties.Join(slot, 2));
        }
        Assert.False(parties.Join(9, 2));
        Assert.False(parties.Join(9, 17));

        parties.Invite(10, 4);
        parties.Invite(11, 4);
        var info = new byte[Parties.InfoSize];
        parties.Write(info, 4);
        Assert.Equal((1u << 9) | (1u << 10), BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(0x40)));
        parties.Write(info, 10);
        Assert.Equal(1u << 3, BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(0x44)));

        parties.ClearInvitations(10);
        parties.Write(info, 4);
        Assert.Equal(1u << 10, BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(0x40)));
    }

    [Fact]
    public async Task PartyMessagesReachTheMembersOnly()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await JoinAsync(server, "Host");
        await using var friend = await JoinAsync(server, "Friend");
        await using var other = await JoinAsync(server, "Other");
        await host.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(1, 3, 100), 1, 1));

        await host.SendAsync(GameMessage.Create(0x139, BitConverter.GetBytes(2), 1, 1));
        Assert.Equal(1, (await friend.ReceiveUntilAsync(0x139)).Last().Origin);
        var info = (await host.ReceiveUntilAsync(0x13A)).Last();
        Assert.Equal(1u << 1, BinaryPrimitives.ReadUInt32LittleEndian(info.Body[0x40..]));

        await host.SendAsync(GameMessage.Create(0x138, BitConverter.GetBytes(1), 1, 1));
        await host.ReceiveUntilAsync(0x13A);
        await friend.SendAsync(GameMessage.Create(0x138, BitConverter.GetBytes(1), 2, 2));
        info = (await friend.ReceiveUntilAsync(0x13A)).Last();
        Assert.Equal(0x80000001u, BinaryPrimitives.ReadUInt32LittleEndian(info.Body));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(info.Body[4..]));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(info.Body[0x44..]));
        await other.ReceiveUntilAsync(0x138);
        await other.ReceiveUntilAsync(0x138);

        var health = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(health, 1);
        await host.SendAsync(GameMessage.Create(0x128, health, 1, 1));
        await friend.ReceiveUntilAsync(0x128);
        Assert.DoesNotContain(await other.ReceiveForAsync(Quiet), m => m.Type == 0x128);

        var leave = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(leave, 1);
        BinaryPrimitives.WriteInt32LittleEndian(leave.AsSpan(4), 2);
        await friend.SendAsync(GameMessage.Create(0x13B, leave, 2, 2));
        await friend.ReceiveUntilAsync(0x13A);
        await host.ReceiveUntilAsync(0x13B);
        await host.SendAsync(GameMessage.Create(0x128, health, 1, 1));
        Assert.DoesNotContain(await friend.ReceiveForAsync(Quiet), m => m.Type == 0x128);
    }
}
