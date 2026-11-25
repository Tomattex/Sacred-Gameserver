using System.Net;
using SacredGameserver.Configuration;
using SacredGameserver.Protocol.Lobby;

namespace SacredGameserver.Tests;

public class ConfigTests
{
    [Fact]
    public void ReadsVanillaGameserverCfg()
    {
        var path = Path.GetTempFileName();
        File.WriteAllText(path, """
            NETWORK_INTERNET : 0
            NETWORK_IP_ADDRESS : 26.166.83.46
            NETWORK_LOBBY : sacred.example.org
            NETWORK_LOBBYPORT : 7066
            NETWORK_NOCONFIRMATION : 0
            NETWORK_PLAYERDATA : 2
            NETWORK_PORT_LISTEN : 2005
            NETWORK_PORT_TCP : 2006
            NETWORK_PRECONFIG_LEVEL : 4
            NETWORK_PRECONFIG_MAXPLAYERS : 16
            NETWORK_PRECONFIG_MODE : 2
            NETWORK_SESSION : My Session
            """);
        try
        {
            var o = ConfigLoader.Load([$"--config={path}"], new Dictionary<string, string?>());
            Assert.Equal("My Session", o.SessionName);
            Assert.Equal(IPAddress.Parse("26.166.83.46"), o.PublicAddress);
            Assert.Equal(GameMode.FreeGame, o.Mode);
            Assert.Equal(SessionLevel.Niobium, o.Level);
            Assert.Equal(16, o.MaxPlayers);
            Assert.False(o.Internet);
            Assert.Equal(ServerFlags.Dedicated | ServerFlags.Preconfigured | ServerFlags.FreeGame | ServerFlags.Niobium, o.Flags);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ArgumentsOverrideEnvironment()
    {
        var o = ConfigLoader.Load(["--name=From args", "--mode=underworld"],
            new Dictionary<string, string?> { ["SACREDGS_NAME"] = "From env", ["SACREDGS_TCP_PORT"] = "2106" });
        Assert.Equal("From args", o.SessionName);
        Assert.Equal(2106, o.TcpPort);
        Assert.Equal(ServerFlags.Campaign | ServerFlags.Underworld, o.Flags & ServerFlags.ModeMask);
    }

    [Fact]
    public void ClosedNetKeepsTheGoldVersionUnlessToldOtherwise()
    {
        var env = new Dictionary<string, string?>();
        Assert.Equal(2028, ConfigLoader.Load(["--closed-net", "--internet", "--lobby-host=lobby"], env).GameVersion);
        Assert.Equal(2025, ConfigLoader.Load(["--client-version=2.25"], env).GameVersion);
        Assert.Throws<ConfigException>(() => ConfigLoader.Load(["--client-version=new"], env));
    }

    [Fact]
    public void UnknownOptionsAreErrors()
    {
        Assert.Throws<ConfigException>(() => ConfigLoader.Load(["--nmae=typo"], new Dictionary<string, string?>()));
    }
}
