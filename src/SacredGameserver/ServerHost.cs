using System.Net;
using System.Threading.Channels;
using SacredGameserver.Configuration;
using SacredGameserver.Control;
using SacredGameserver.Game;
using SacredGameserver.Lobby;
using SacredGameserver.Logging;
using SacredGameserver.Network;
using SacredGameserver.Protocol;
using SacredGameserver.Protocol.Lan;
using SacredGameserver.Protocol.Lobby;
using SacredGameserver.Tools;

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
        var publicAddress = _options.PublicAddress ?? LanAnnouncer.DetectAddress();

        await using var net = new TinCatServer(new IPEndPoint(_options.BindAddress, _options.TcpPort), 16, _events.Writer);
        await using var recorder = _options.CapturePath is { } capture ? new MessageRecorder(capture) : null;
        var session = new GameSession(_options, net, checksums) { PublicAddress = publicAddress, Recorder = recorder };
        if (recorder is not null)
        {
            Log.Info($"Recording every game message to {_options.CapturePath}");
        }

        LanAnnouncer? lan = null;
        if (_options.LanPort > 0)
        {
            lan = new LanAnnouncer(_options.LanPort, publicAddress, address => new LanAnnouncement(
                ProtocolVersion.Check(_options.GameVersion),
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
            session.PlayerJoined += p => lobby.PlayerJoined(p.LobbyId, p.HeroSlot);
            session.PlayerLeft += p => lobby.PlayerLeft(p.LobbyId, p.HeroSlot);
            session.AtLobby = () => lobby.LoggedIn;
            if (_options.ClosedNet)
            {
                session.PlayerJoined += p => lobby.RequestCharacter(p.LobbyId, p.HeroSlot);
                session.CharacterSaved += (p, data) =>
                {
                    if (!lobby.StoreCharacter(p.LobbyId, p.HeroSlot, data))
                    {
                        Log.Warning($"Could not store {p}'s character at the lobby");
                    }
                };
            }
        }

        ControlSocket? control = _options.ControlPath is { } controlPath
            ? new ControlSocket(controlPath, line => ExecuteAsync(session, line))
            : null;

        net.Start();
        lan?.Start();
        lobby?.Start();
        control?.Start();
        Log.Info($"Session '{_options.SessionName}' ({_options.Mode}, {_options.Level}, {_options.MaxPlayers} players) " +
                 $"at {publicAddress}:{_options.TcpPort}");

        var console = Console.IsInputRedirected ? Task.CompletedTask : Task.Run(() => ConsoleLoop(session, token), token);
        try
        {
            await session.RunAsync(_events.Reader, token).ConfigureAwait(false);
        }
        finally
        {
            // The game task has ended: the session is ours. Its last messages and the characters it saves leave
            // before the network and the lobby connection close.
            session.Shutdown();
            if (control is not null)
            {
                await control.DisposeAsync().ConfigureAwait(false);
            }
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
            ProtocolVersion.Check(host._options.GameVersion),
            host._options.LobbyChannel);

        public void CharacterReceived(int lobbyId, int block, byte[] data) =>
            host.Post(() => session.OnLobbyCharacter(lobbyId, block, data));

        public void KickByLobbyId(int lobbyId, string reason) => host.Post(() => session.KickByLobbyId(lobbyId, reason));

        public void Announce(string text)
        {
            Log.Info($"Important message from the lobby: {text}");
            host.Post(() => session.BroadcastSystemChat(text));
        }

        public void LobbyLost() => host.Post(session.LobbyLost);

        public void LobbyBack() => host.Post(session.LobbyBack);

        public void LobbyShutdown(string text)
        {
            Log.Warning($"The lobby asks to shut down: {text}");
            host.Post(() => session.BroadcastSystemChat(text.Length > 0 ? text : "The server is shutting down."));
        }
    }

    private void Post(Action action) => _events.Writer.TryWrite(new Command(action));

    /// <summary>Runs an operator command on the game task and returns its output.</summary>
    private Task<string> ExecuteAsync(GameSession session, string line)
    {
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() => done.TrySetResult(ServerCommands.Execute(session, line)));
        return done.Task;
    }

    private void ConsoleLoop(GameSession session, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var line = Console.ReadLine();
            if (line is null)
            {
                return;
            }
            if (line.Trim().Length == 0)
            {
                continue;
            }
            _ = ExecuteAsync(session, line).ContinueWith(t => Log.Info(t.Result), TaskContinuationOptions.OnlyOnRanToCompletion);
        }
    }
}
