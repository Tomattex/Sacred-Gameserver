using System.Text;
using SacredGameserver.Game;

namespace SacredGameserver.Control;

/// <summary>The operator's commands, from the console or the control socket. Run on the game task.</summary>
public static class ServerCommands
{
    public const string Help = "Commands: status, kick <slot>, say <text>, save, quit";

    public static string Execute(GameSession session, string line)
    {
        var parts = line.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return Help;
        }
        switch (parts[0].ToLowerInvariant())
        {
            case "status":
            case "players":
                return Status(session);
            case "kick" when parts.Length == 2 && int.TryParse(parts[1], out var slot):
                return session.Kick(slot, "kicked by the server") ? $"Kicked #{slot}" : $"Nobody in slot {slot}";
            case "say" when parts.Length == 2:
                session.BroadcastSystemChat(parts[1]);
                return "Sent";
            case "save":
                return $"Saving {session.SaveCharacters()} character(s)";
            case "quit":
            case "exit":
            case "stop":
                Program.RequestShutdown();
                return "Shutting down";
            default:
                return Help;
        }
    }

    private static string Status(GameSession session)
    {
        var text = new StringBuilder();
        text.Append($"{session.PlayerCount} player(s), running: {session.Running}");
        foreach (var p in session.Players)
        {
            text.Append($"\n  #{p.Slot} {p.Name} [{p.State}{(p.IsHost ? ", host" : "")}] {p.EndPoint} rtt {p.RoundTrip} ms");
        }
        return text.ToString();
    }
}
