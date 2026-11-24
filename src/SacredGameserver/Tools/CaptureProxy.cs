using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SacredGameserver.Logging;
using SacredGameserver.Protocol.Game;
using SacredGameserver.Protocol.Lan;
using SacredGameserver.Protocol.TinCat;

namespace SacredGameserver.Tools;

/// <summary>
/// Sits between players and another gameserver (the original, for one) and records every game message both ways,
/// decoded, as JSON lines. Frames are forwarded unchanged. The upstream server's LAN announcement is repeated with
/// the proxy's port, so players find the session in the LAN list.
/// <code>sacred-gameserver proxy --upstream=127.0.0.1:2016 [--listen=2006] [--capture=capture.jsonl] [--lan-port=2005]</code>
/// </summary>
public sealed class CaptureProxy
{
    private const string NamePrefix = "[capture] ";

    private readonly IPEndPoint _upstream;
    private readonly int _listenPort;
    private readonly int _lanPort;
    private readonly StreamWriter _capture;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Lock _captureLock = new();
    private int _connections;

    private CaptureProxy(IPEndPoint upstream, int listenPort, int lanPort, StreamWriter capture)
    {
        _upstream = upstream;
        _listenPort = listenPort;
        _lanPort = lanPort;
        _capture = capture;
    }

    public static async Task<int> RunAsync(string[] args, CancellationToken token)
    {
        string? Arg(string name) => args.FirstOrDefault(a => a.StartsWith($"--{name}=", StringComparison.Ordinal))?[(name.Length + 3)..];

        var upstream = Arg("upstream");
        if (upstream is null || !IPEndPoint.TryParse(upstream, out var upstreamEndPoint))
        {
            Console.Error.WriteLine("proxy: --upstream=<ipv4:port> of the gameserver to record is required");
            return 2;
        }
        var listen = int.Parse(Arg("listen") ?? "2006");
        var lanPort = int.Parse(Arg("lan-port") ?? "2005");
        var path = Arg("capture") ?? $"capture-{DateTime.Now:yyyyMMdd-HHmmss}.jsonl";

        await using var file = new StreamWriter(path, append: false, new UTF8Encoding(false));
        var proxy = new CaptureProxy(upstreamEndPoint, listen, lanPort, file);
        Log.Info($"Recording {upstreamEndPoint} on port {listen} to {path}");
        var lan = lanPort > 0 ? proxy.RepeatAnnouncementsAsync(token) : Task.CompletedTask;
        await proxy.AcceptLoopAsync(token).ConfigureAwait(false);
        await lan.ConfigureAwait(false);
        return 0;
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        using var listener = new TcpListener(IPAddress.Any, _listenPort);
        listener.Start();
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            var id = Interlocked.Increment(ref _connections);
            _ = HandleAsync(id, client, token);
        }
    }

    private async Task HandleAsync(int id, TcpClient client, CancellationToken token)
    {
        using var _ = client;
        using var server = new TcpClient { NoDelay = true };
        client.NoDelay = true;
        try
        {
            await server.ConnectAsync(_upstream, token).ConfigureAwait(false);
        }
        catch (SocketException ex)
        {
            Log.Warning($"#{id}: upstream {_upstream} refused: {ex.SocketErrorCode}");
            return;
        }
        Log.Info($"#{id}: {client.Client.RemoteEndPoint} connected");
        Record(id, "open", new { remote = client.Client.RemoteEndPoint?.ToString() });
        await using var fromClient = new TinCatStream(client.GetStream());
        await using var fromServer = new TinCatStream(server.GetStream());
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var up = PumpAsync(id, "c2s", fromClient, fromServer, cts);
        var down = PumpAsync(id, "s2c", fromServer, fromClient, cts);
        await Task.WhenAny(up, down).ConfigureAwait(false);
        await cts.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(up, down).ConfigureAwait(false);
        Record(id, "close", null);
        Log.Info($"#{id}: closed");
    }

    private async Task PumpAsync(int id, string direction, TinCatStream from, TinCatStream to, CancellationTokenSource cts)
    {
        try
        {
            while (!cts.IsCancellationRequested)
            {
                var frame = await from.ReadAsync(cts.Token).ConfigureAwait(false);
                if (frame is null)
                {
                    return;
                }
                await to.WriteAsync(frame.Header, frame.Body, cts.Token).ConfigureAwait(false);
                Decode(id, direction, frame);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or TinCatProtocolException or EndOfStreamException)
        {
        }
    }

    private void Decode(int id, string direction, TinCatFrame frame)
    {
        if (frame.Header.Type != TinCatMessageType.CustomData)
        {
            Record(id, direction, new { tincat = frame.Header.Type.ToString(), source = frame.Header.Source, destination = frame.Header.Destination, size = frame.Body.Length });
            return;
        }
        if (!CustomData.TryRead(frame.Body, out var module, out var type, out var data))
        {
            return;
        }
        if (module != CustomData.GameModule)
        {
            Record(id, direction, new { module, type, data = Convert.ToHexString(data.Span) });
            return;
        }
        if (!MessagePacking.TryUnpack(data.Span, out var block, out var error))
        {
            Record(id, direction, new { error, data = Convert.ToHexString(data.Span) });
            return;
        }
        foreach (var m in GameMessage.Split(block))
        {
            Record(id, direction, new
            {
                type = $"0x{m.Type:X3}",
                name = MessageType.Name(m.Type),
                origin = m.Origin,
                sender = m.Sender,
                seq = m.Sequence,
                size = m.Body.Length,
                body = Convert.ToHexString(m.Body),
            });
        }
    }

    private void Record(int connection, string direction, object? data)
    {
        var line = JsonSerializer.Serialize(new { t = _clock.ElapsedMilliseconds, c = connection, d = direction, m = data });
        lock (_captureLock)
        {
            _capture.WriteLine(line);
            _capture.Flush();
        }
    }

    /// <summary>Repeats the upstream's LAN announcements with the proxy's port and a marked name.</summary>
    private async Task RepeatAnnouncementsAsync(CancellationToken token)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        socket.Bind(new IPEndPoint(IPAddress.Any, _lanPort));
        var buffer = new byte[2048];
        while (!token.IsCancellationRequested)
        {
            SocketReceiveFromResult received;
            try
            {
                received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            if (!LanAnnouncement.TryParse(buffer.AsSpan(0, received.ReceivedBytes), out var a) ||
                a.Port != _upstream.Port || a.Name.StartsWith(NamePrefix, StringComparison.Ordinal))
            {
                continue;
            }
            var repeated = a with { Port = (ushort)_listenPort, Name = NamePrefix + a.Name };
            await socket.SendToAsync(repeated.ToDatagram(), SocketFlags.None, new IPEndPoint(IPAddress.Broadcast, _lanPort), token)
                .ConfigureAwait(false);
        }
    }
}
