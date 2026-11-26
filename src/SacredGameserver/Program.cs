using System.Collections;
using System.Runtime.InteropServices;
using SacredGameserver;
using SacredGameserver.Configuration;
using SacredGameserver.Logging;
using SacredGameserver.Tools;

return await Program.MainAsync(args);

internal static partial class Program
{
    private static readonly CancellationTokenSource Shutdown = new();

    public static void RequestShutdown() => Shutdown.Cancel();

    public static async Task<int> MainAsync(string[] args)
    {
        if (args.Contains("--help") || args.Contains("-h"))
        {
            PrintHelp();
            return 0;
        }
        if (args.Length > 0 && args[0] == "proxy")
        {
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                RequestShutdown();
            };
            return await CaptureProxy.RunAsync(args[1..], Shutdown.Token);
        }

        ServerOptions options;
        try
        {
            var environment = Environment.GetEnvironmentVariables()
                .Cast<DictionaryEntry>()
                .ToDictionary(e => (string)e.Key, e => (string?)e.Value);
            options = ConfigLoader.Load(args, environment);
        }
        catch (ConfigException ex)
        {
            Console.Error.WriteLine($"Configuration error: {ex.Message}");
            return 2;
        }

        Log.MinimumLevel = options.LogLevel;
        Log.Start(options.LogFile);

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            RequestShutdown();
        };
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
        {
            ctx.Cancel = true;
            RequestShutdown();
        });

        var exitCode = 0;
        try
        {
            await new ServerHost(options).RunAsync(Shutdown.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Error("Fatal error", ex);
            exitCode = 1;
        }
        Log.Info("Gameserver stopped");
        await Log.StopAsync();
        return exitCode;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            sacred-gameserver - headless gameserver for Sacred Gold

            Options (also SACREDGS_<NAME> environment variables, or Gameserver.cfg keys):
              --config=<path>            read a Gameserver.cfg (default: ./Gameserver.cfg if present)
              --name=<text>              session name
              --password=<text>          session password
              --max-players=<1-16>
              --mode=<free|pk|campaign|underworld>
              --level=<bronze|silver|gold|platinum|niobium>
              --tcp-port=<port>          port players connect to (2006)
              --lan-port=<port>          LAN game list port, 0 to disable (2005)
              --bind=<address>           local address to listen on
              --public-address=<ipv4>    address announced to players
              --internet                 register at a lobby server
              --lobby-host=<host>        lobby server (NETWORK_LOBBY)
              --lobby-port=<port>        lobby port (7066)
              --lobby-channel=<n>        lobby channel, 5 is Open Net
              --closed-net               characters from the lobby (Closed Net)
              --client-version=<2.28>    game version players must have
              --character-backups=<dir>  copies of Closed Net characters, '' for none
              --game-dir=<path>          Sacred folder, for --data-check=files
              --data-check=<files|first-player|off>
              --insecure                 turn off the cheat checks
              --log-file=<path>          '' to log to the console only
              --log-level=<trace|debug|info|warning|error>
              --trace-messages           log every game message
              --capture=<file.jsonl>     record every game message in full

            Console commands: status, kick <slot>, say <text>, quit

            sacred-gameserver proxy --upstream=<ip:port> [--listen=2006] [--capture=<file.jsonl>] [--lan-port=2005]
              records the traffic between players and another gameserver (the original) as JSON lines
            """);
    }
}
