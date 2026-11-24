using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.Channels;
using SacredGameserver.Configuration;
using SacredGameserver.Game;
using SacredGameserver.Lobby;
using SacredGameserver.Logging;
using SacredGameserver.Network;
using SacredGameserver.Protocol;
using SacredGameserver.Protocol.Lan;
using SacredGameserver.Protocol.Lobby;

namespace SacredGameserver;

/// <summary>Wires the network, the session and the announcements together and runs them until shutdown.</summary>
public sealed class ServerHost
{
    private readonly ServerOptions _options;
    private readonly Channel<NetEvent> _events = Channel.CreateUnbounded<NetEvent>(
        new UnboundedChannelOptions { SingleReader = true });

    public ServerHost(ServerOptions options)
    {
        _options = options;
    }

    public async Task RunAsync(CancellationToken token)
    {
        var checksums = DataChecksums.Create(_options);
        var publicAddress = _options.PublicAddress ?? DetectAddress();

        await using var net = new TinCatServer(new IPEndPoint(_options.BindAddress, _options.TcpPort), 16, _events.Writer);
        var session = new GameSession(_options, net, checksums) { PublicAddress = publicAddress };

        LanAnnouncer? lan = null;
        if (_options.LanPort > 0)
        {
            lan = new LanAnnouncer(_options.LanPort, _options.PublicAddress, address => new LanAnnouncement(
                ProtocolVersion.Check(),
                (ushort)_options.TcpPort,
                address,
                session.Flags,
                (byte)session.PlayerCount,
                (byte)_options.MaxPlayers,
                _options.SessionName));
            session.Changed += lan.Poke;
        }

        LobbyClient? lobby = null;
        if (_options.Internet)
        {
            lobby = new LobbyClient(_options.LobbyHost, _options.LobbyPort, new LobbyBridge(this, session, publicAddress));
            session.Changed += lobby.UpdateInfo;
            session.PlayerJoined += p => lobby.PlayerJoined(p.LobbyId, p.Slot);
            session.PlayerLeft += p => lobby.PlayerLeft(p.LobbyId, p.Slot);
        }

        net.Start();
        lan?.Start();
        lobby?.Start();
        Log.Info($"Session '{_options.SessionName}' ({_options.Mode}, {_options.Level}, {_options.MaxPlayers} players) " +
                 $"at {publicAddress}:{_options.TcpPort}");

        var console = Console.IsInputRedirected ? Task.CompletedTask : Task.Run(() => ConsoleLoop(session, token), token);
        try
        {
            await session.RunAsync(_events.Reader, token).ConfigureAwait(false);
        }
        finally
        {
            if (lobby is not null)
            {
                await lobby.DisposeAsync().ConfigureAwait(false);
            }
            if (lan is not null)
            {
                await lan.DisposeAsync().ConfigureAwait(false);
            }
        }
        _ = console;
    }

    /// <summary>The lobby's view of the session; calls from the lobby's task are posted to the game task.</summary>
    private sealed class LobbyBridge(ServerHost host, GameSession session, IPAddress lanAddress) : ILobbySession
    {
        public ServerInfo CurrentInfo(IPAddress externalAddress) => new(
            host._options.SessionName,
            lanAddress,
            externalAddress,
            host._options.TcpPort,
            session.PlayerCount,
            host._options.MaxPlayers,
            session.Flags,
            ProtocolVersion.Check(),
            host._options.LobbyChannel);

        public void KickByLobbyId(int lobbyId, string reason) => host.Post(() => session.KickByLobbyId(lobbyId, reason));

        public void Announce(string text)
        {
            Log.Info($"Important message from the lobby: {text}");
            host.Post(() => session.BroadcastSystemChat(text));
        }

        public void LobbyShutdown(string text)
        {
            Log.Warning($"The lobby asks to shut down: {text}");
            host.Post(() => session.BroadcastSystemChat(text.Length > 0 ? text : "The server is shutting down."));
        }
    }

    private void Post(Action action) => _events.Writer.TryWrite(new Command(action));

    private void ConsoleLoop(GameSession session, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var line = Console.ReadLine();
            if (line is null)
            {
                return;
            }
            var parts = line.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                continue;
            }
            switch (parts[0].ToLowerInvariant())
            {
                case "status":
                case "players":
                    Post(() =>
                    {
                        Log.Info($"{session.PlayerCount} player(s), running: {session.Running}");
                        foreach (var p in session.Players)
                        {
                            Log.Info($"  #{p.Slot} {p.Name} [{p.State}{(p.IsHost ? ", host" : "")}] {p.EndPoint} rtt {p.RoundTrip} ms");
                        }
                    });
                    break;
                case "kick" when parts.Length == 2 && int.TryParse(parts[1], out var slot):
                    Post(() => session.Kick(slot, "kicked by the server"));
                    break;
                case "say" when parts.Length == 2:
                    var text = parts[1];
                    Post(() => session.BroadcastSystemChat(text));
                    break;
                case "quit":
                case "exit":
                    Program.RequestShutdown();
                    return;
                default:
                    Log.Info("Commands: status, kick <slot>, say <text>, quit");
                    break;
            }
        }
    }

    private static IPAddress DetectAddress()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }
            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                {
                    return ua.Address;
                }
            }
        }
        return IPAddress.Loopback;
    }
}
