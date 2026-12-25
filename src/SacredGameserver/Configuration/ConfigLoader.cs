using System.Globalization;
using System.Net;
using SacredGameserver.Logging;

namespace SacredGameserver.Configuration;

/// <summary>
/// Builds <see cref="ServerOptions"/> from, in increasing priority: a <c>Gameserver.cfg</c> (the vanilla
/// <c>KEY : value</c> format), <c>SACREDGS_*</c> environment variables and <c>--key=value</c> arguments.
/// Unknown keys are errors, so typos don't go unnoticed.
/// </summary>
public static class ConfigLoader
{
    public const string EnvironmentPrefix = "SACREDGS_";

    // Vanilla Gameserver.cfg keys and the option each one sets.
    private static readonly Dictionary<string, string> CfgKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["NETWORK_SESSION"] = "name",
        ["NETWORK_PASSWORD"] = "password",
        ["NETWORK_PRECONFIG_MAXPLAYERS"] = "max-players",
        ["NETWORK_PRECONFIG_MODE"] = "mode",
        ["NETWORK_PRECONFIG_LEVEL"] = "level",
        ["NETWORK_PORT_TCP"] = "tcp-port",
        ["NETWORK_PORT_LISTEN"] = "lan-port",
        ["NETWORK_IP_ADDRESS"] = "public-address",
        ["NETWORK_INTERNET"] = "internet",
        ["NETWORK_LOBBY"] = "lobby-host",
        ["NETWORK_LOBBYPORT"] = "lobby-port",
        ["NETWORK_PLAYERDATA"] = "player-data",
        ["NETWORK_NOCONFIRMATION"] = "",
        ["NETWORK_SPEEDSETTINGS"] = "",
        ["NETWORK_EXTPLAYERDATA"] = "",
    };

    public static ServerOptions Load(IReadOnlyList<string> args, IDictionary<string, string?> environment)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var cfgPath = FindArgument(args, "config");
        if (cfgPath is not null || File.Exists("Gameserver.cfg"))
        {
            foreach (var (key, value) in ReadCfg(cfgPath ?? "Gameserver.cfg"))
            {
                values[key] = value;
            }
        }

        foreach (var (name, value) in environment)
        {
            if (name.StartsWith(EnvironmentPrefix, StringComparison.OrdinalIgnoreCase) && value is not null)
            {
                values[name[EnvironmentPrefix.Length..].Replace('_', '-').ToLowerInvariant()] = value;
            }
        }

        foreach (var arg in args)
        {
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                throw new ConfigException($"unexpected argument '{arg}'");
            }
            var eq = arg.IndexOf('=');
            var key = eq < 0 ? arg[2..] : arg[2..eq];
            values[key] = eq < 0 ? "true" : arg[(eq + 1)..];
        }

        var options = new ServerOptions();
        foreach (var (key, value) in values)
        {
            Apply(options, key, value);
        }
        var errors = options.Validate().ToList();
        if (errors.Count > 0)
        {
            throw new ConfigException(string.Join("; ", errors));
        }
        return options;
    }

    public static IEnumerable<(string Key, string Value)> ReadCfg(string path)
    {
        if (!File.Exists(path))
        {
            throw new ConfigException($"config file '{path}' not found");
        }
        foreach (var raw in File.ReadLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }
            var colon = line.IndexOf(':');
            if (colon < 0)
            {
                throw new ConfigException($"{path}: cannot parse '{line}'");
            }
            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (CfgKeys.TryGetValue(key, out var option))
            {
                if (option.Length > 0)
                {
                    yield return (option, value);
                }
            }
            else
            {
                yield return (key.ToLowerInvariant(), value);
            }
        }
    }

    private static string? FindArgument(IReadOnlyList<string> args, string key)
    {
        var prefix = $"--{key}=";
        return args.FirstOrDefault(a => a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))?[prefix.Length..];
    }

    private static void Apply(ServerOptions o, string key, string value)
    {
        switch (key.ToLowerInvariant())
        {
            case "config":
                break;
            case "name":
                o.SessionName = value;
                break;
            case "password":
                o.Password = value;
                break;
            case "max-players":
                o.MaxPlayers = Int(key, value);
                break;
            case "mode":
                o.Mode = ParseMode(value);
                break;
            case "level":
                o.Level = ParseLevel(value);
                break;
            case "tcp-port":
                o.TcpPort = Int(key, value);
                break;
            case "lan-port":
                o.LanPort = Int(key, value);
                break;
            case "bind":
                o.BindAddress = Address(key, value) ?? IPAddress.Any;
                break;
            case "public-address":
                o.PublicAddress = Address(key, value);
                break;
            case "internet":
                o.Internet = Bool(key, value);
                break;
            case "lobby-host":
                o.LobbyHost = value;
                break;
            case "lobby-port":
                o.LobbyPort = Int(key, value);
                break;
            case "lobby-channel":
                o.LobbyChannel = Int(key, value);
                break;
            case "closed-net":
                o.ClosedNet = Bool(key, value);
                break;
            case "character-backups":
                o.CharacterBackups = value.Length == 0 ? null : value;
                break;
            case "client-version":
                o.GameVersion = Version(key, value);
                break;
            case "player-data":
                o.PlayerData = Int(key, value);
                break;
            case "game-dir":
                o.GameDirectory = value.Length == 0 ? null : value;
                break;
            case "item-check":
                o.ItemCheck = value.ToLowerInvariant() switch
                {
                    "off" => ItemCheckMode.Off,
                    "log" => ItemCheckMode.Log,
                    "repair" => ItemCheckMode.Repair,
                    _ => throw new ConfigException($"{key}: expected off, log or repair"),
                };
                break;
            case "data-check":
                o.DataCheck = value.ToLowerInvariant() switch
                {
                    "files" => DataCheckMode.GameFiles,
                    "first-player" => DataCheckMode.FirstPlayer,
                    "off" => DataCheckMode.Off,
                    _ => throw new ConfigException($"{key}: expected files, first-player or off"),
                };
                break;
            case "insecure":
                o.Insecure = Bool(key, value);
                break;
            case "first-contact-timeout":
                o.FirstContactTimeout = TimeSpan.FromSeconds(Int(key, value));
                break;
            case "log-file":
                o.LogFile = value.Length == 0 ? null : value;
                break;
            case "log-level":
                o.LogLevel = Enum.TryParse<LogLevel>(value, ignoreCase: true, out var level)
                    ? level
                    : throw new ConfigException($"{key}: unknown level '{value}'");
                break;
            case "trace-messages":
                o.TraceMessages = Bool(key, value);
                break;
            case "capture":
                o.CapturePath = value.Length == 0 ? null : value;
                break;
            case "control":
                o.ControlPath = value.Length == 0 ? null : value;
                break;
            default:
                throw new ConfigException($"unknown option '{key}'");
        }
    }

    // NETWORK_PRECONFIG_MODE: 2 free game, 3 player killer, 4 campaign, 5 underworld campaign (0x4D4A3B).
    private static GameMode ParseMode(string value) => value.ToLowerInvariant() switch
    {
        "2" or "free" => GameMode.FreeGame,
        "3" or "pk" or "playerkiller" => GameMode.PlayerKiller,
        "4" or "campaign" => GameMode.Campaign,
        "5" or "underworld" => GameMode.CampaignUnderworld,
        _ => throw new ConfigException($"mode: expected free, pk, campaign or underworld (2-5), got '{value}'"),
    };

    // NETWORK_PRECONFIG_LEVEL: 1 silver, 2 gold, 3 platinum, 4 niobium, anything else bronze (0x4D4D0F).
    private static SessionLevel ParseLevel(string value) => value.ToLowerInvariant() switch
    {
        "1" or "silver" => SessionLevel.Silver,
        "2" or "gold" => SessionLevel.Gold,
        "3" or "platinum" => SessionLevel.Platinum,
        "4" or "niob" or "niobium" => SessionLevel.Niobium,
        "0" or "bronze" => SessionLevel.Bronze,
        _ => throw new ConfigException($"level: expected bronze, silver, gold, platinum or niobium (0-4), got '{value}'"),
    };

    private static int Int(string key, string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
            ? n
            : throw new ConfigException($"{key}: '{value}' is not a number");

    /// <summary>A game version, "2.28" or 2028.</summary>
    private static int Version(string key, string value)
    {
        var parts = value.Split('.');
        if (parts.Length == 2 && int.TryParse(parts[0], out var major) && int.TryParse(parts[1], out var minor) &&
            minor is >= 0 and < 100)
        {
            return major * 1000 + minor;
        }
        return int.TryParse(value, out var number) && number > 0
            ? number
            : throw new ConfigException($"{key}: '{value}' is not a game version like 2.28");
    }

    private static bool Bool(string key, string value) => value.ToLowerInvariant() switch
    {
        "1" or "true" or "yes" or "on" => true,
        "0" or "false" or "no" or "off" => false,
        _ => throw new ConfigException($"{key}: '{value}' is not a boolean"),
    };

    private static IPAddress? Address(string key, string value)
    {
        if (value.Length == 0 || value == "0")
        {
            return null;
        }
        return IPAddress.TryParse(value, out var address)
            ? address
            : throw new ConfigException($"{key}: '{value}' is not an IP address");
    }
}

public sealed class ConfigException(string message) : Exception(message);
