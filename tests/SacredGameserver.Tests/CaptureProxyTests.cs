using System.Net;
using System.Net.Sockets;
using SacredGameserver.Configuration;
using SacredGameserver.Protocol.Game;
using SacredGameserver.Tools;

namespace SacredGameserver.Tests;

public class CaptureProxyTests
{
    [Fact]
    public async Task RecordsBothDirections()
    {
        await using var server = await TestServer.StartAsync(new ServerOptions());
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var proxyPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var capture = Path.GetTempFileName();

        using var cts = new CancellationTokenSource();
        var proxy = CaptureProxy.RunAsync(
            [$"--upstream=127.0.0.1:{server.Port}", $"--listen={proxyPort}", $"--capture={capture}", "--lan-port=0"], cts.Token);
        await Task.Delay(200);

        await using (var client = await FakeClient.ConnectAsync(proxyPort))
        {
            await client.SendAsync(GameMessage.Create(MessageType.FirstContact, FakeClient.FirstContactBody("Recorded")));
            await client.ReceiveUntilAsync(MessageType.TimeSync);
        }
        await Task.Delay(200);
        await cts.CancelAsync();
        await proxy;

        var lines = await File.ReadAllLinesAsync(capture);
        File.Delete(capture);
        Assert.Contains(lines, l => l.Contains("\"d\":\"c2s\"") && l.Contains("FIRSTCONTACT"));
        Assert.Contains(lines, l => l.Contains("\"d\":\"s2c\"") && l.Contains("WELCOME"));
    }
}
