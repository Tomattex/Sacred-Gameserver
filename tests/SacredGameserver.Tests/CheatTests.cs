using System.Buffers.Binary;
using SacredGameserver.Configuration;
using SacredGameserver.Game;
using SacredGameserver.Protocol.Game;
using static SacredGameserver.Tests.SectorTests;

namespace SacredGameserver.Tests;

public class CheatTests
{
    private static async Task<uint?> RefusalAsync(TestServer server, Action<byte[]> hero)
    {
        await using var client = await FakeClient.ConnectAsync(server.Port);
        var body = FakeClient.FirstContactBody("Hero");
        hero(body);
        await client.SendAsync(GameMessage.Create(MessageType.FirstContact, body));
        var answer = await client.ReceiveUntilAsync(MessageType.Refused, MessageType.Welcome);
        return answer[^1].Type == MessageType.Refused ? BinaryPrimitives.ReadUInt32LittleEndian(answer[^1].Body) : null;
    }

    private static void Level(byte[] body, int level) =>
        BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(FirstContact.HeroOffset), level);

    private static void DeadHardcore(byte[] body)
    {
        body[FirstContact.HeroOffset + 0xF3] = 1;
        body[FirstContact.HeroOffset + 0xF9] = 1;
    }

    [Fact]
    public async Task HeroesOutsideTheLevelBracketAreRefused()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions { Level = SessionLevel.Gold });
        Assert.Equal((uint)RefuseReason.LevelRequirements, await RefusalAsync(server, b => Level(b, 59)));
        Assert.Equal((uint)RefuseReason.LevelRequirements, await RefusalAsync(server, b => Level(b, 141)));
        Assert.Null(await RefusalAsync(server, b => Level(b, 140)));
        // The client may ask to skip the level test, not the one for a dead hardcore hero.
        Assert.Null(await RefusalAsync(server, b => b[9] = 1));
        Assert.Equal((uint)RefuseReason.LevelRequirements, await RefusalAsync(server, b =>
        {
            Level(b, 100);
            DeadHardcore(b);
        }));
    }

    [Fact]
    public async Task InsecureSessionsTakeAnyHero()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions { Level = SessionLevel.Niobium, Insecure = true });
        Assert.Null(await RefusalAsync(server, DeadHardcore));
    }

    [Fact]
    public void BracketsFollowTheSessionLevel()
    {
        var brackets = LevelBrackets.Vanilla;
        Assert.False(brackets.Admits(0, SessionLevel.Bronze));
        Assert.True(brackets.Admits(60, SessionLevel.Bronze));
        Assert.False(brackets.Admits(61, SessionLevel.Bronze));
        Assert.False(brackets.Admits(19, SessionLevel.Silver));
        Assert.True(brackets.Admits(100, SessionLevel.Silver));
        Assert.True(brackets.Admits(180, SessionLevel.Platinum));
        Assert.True(brackets.Admits(500, SessionLevel.Niobium));
        Assert.False(brackets.Admits(139, SessionLevel.Niobium));
    }

    [Fact]
    public async Task HeroTurnedIntoACreatureGetsItsPlayerKickedAsACheater()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await JoinAsync(server, "Host");
        await using var cheater = await JoinAsync(server, "Cheater");
        await cheater.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(2, 3, 100), 2, 2));
        await cheater.SendAsync(GameMessage.Create(WorldCache.UpdatePos, CreatePos(2, 0x20, 100), 2, 2));

        var kick = (await cheater.ReceiveUntilAsync(MessageType.Kick)).Last();
        Assert.Equal(7, BinaryPrimitives.ReadInt32LittleEndian(kick.Body));
        var heard = await host.ReceiveUntilAsync(MessageType.PlayerLeft);
        var notice = heard.Single(m => m.Type == MessageType.Error);
        Assert.Equal(0x6Bu, BinaryPrimitives.ReadUInt32LittleEndian(notice.Body));
        Assert.Equal(2, notice.Origin);
        Assert.Equal(7, BinaryPrimitives.ReadInt32LittleEndian(heard[^1].Body));
        Assert.DoesNotContain(heard, m => m.Type == WorldCache.UpdatePos);
    }

    [Fact]
    public async Task HeroChangingClassIsKicked()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await JoinAsync(server, "Host");
        await using var vampiress = await JoinAsync(server, "Vampiress");
        await using var changer = await JoinAsync(server, "Changer");
        await vampiress.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(2, 6, 100), 2, 2));
        await vampiress.SendAsync(GameMessage.Create(WorldCache.UpdatePos, CreatePos(2, 7, 100), 2, 2));
        await changer.SendAsync(GameMessage.Create(WorldCache.CreatePos, CreatePos(3, 3, 100), 3, 3));
        await changer.SendAsync(GameMessage.Create(WorldCache.UpdatePos, CreatePos(3, 4, 100), 3, 3));

        var kick = (await changer.ReceiveUntilAsync(MessageType.Kick)).Last();
        Assert.Equal(13, BinaryPrimitives.ReadInt32LittleEndian(kick.Body));
        var left = (await host.ReceiveUntilAsync(MessageType.PlayerLeft)).Last();
        Assert.Equal(3, left.Origin);
        Assert.DoesNotContain(await vampiress.ReceiveForAsync(TimeSpan.FromMilliseconds(300)), m => m.Type == MessageType.Kick);
    }

    [Fact]
    public async Task ReportedCheatIsAnnouncedForLobbyPlayers()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        await using var host = await JoinAsync(server, "Host");
        await using var cheater = await FakeClient.ConnectAsync(server.Port);
        var body = FakeClient.FirstContactBody("Cheater");
        BinaryPrimitives.WriteInt32LittleEndian(body, 1234);
        await cheater.SendAsync(GameMessage.Create(MessageType.FirstContact, body));
        await cheater.ReceiveUntilAsync(MessageType.TimeSync);

        await cheater.SendAsync(GameMessage.Create(MessageType.PlayerLeft, BitConverter.GetBytes(7), 2, 2));
        var heard = await host.ReceiveUntilAsync(MessageType.PlayerLeft);
        var notice = heard.Single(m => m.Type == MessageType.Error);
        Assert.Equal(0x6Bu, BinaryPrimitives.ReadUInt32LittleEndian(notice.Body));
        Assert.Equal(2, notice.Origin);
    }
}
