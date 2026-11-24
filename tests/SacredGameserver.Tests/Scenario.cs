using System.Buffers.Binary;
using System.Net;
using System.Text;
using SacredGameserver.Protocol.Game;

namespace SacredGameserver.Tests;

/// <summary>
/// A scripted two-player session that can be played against any gameserver; the transcript (what each player
/// receives after each step) is what gets compared between the original and this implementation.
/// </summary>
internal static class Scenario
{
    public static async Task<List<string>> RunAsync(IPEndPoint server, Func<string, byte[]> firstContact)
    {
        var log = new List<string>();
        try
        {
            await PlayAsync(server, firstContact, log);
        }
        catch (Exception ex)
        {
            log.Add($"!! {ex.GetType().Name}: {ex.Message}");
        }
        return log;
    }

    private static async Task PlayAsync(IPEndPoint server, Func<string, byte[]> firstContact, List<string> log)
    {
        var wait = TimeSpan.FromMilliseconds(700);

        async Task Record(string step, params (string Name, FakeClient Client)[] clients)
        {
            log.Add($"== {step}");
            Console.WriteLine($"== {step}");
            foreach (var (name, client) in clients)
            {
                foreach (var m in await client.ReceiveForAsync(wait))
                {
                    var preview = Convert.ToHexString(m.Body[..Math.Min(m.Body.Length, 24)]);
                    log.Add($"{name} <- {MessageType.Name(m.Type),-16} origin {m.Origin,2} {m.Body.Length,6}b {preview}");
                }
            }
        }

        await using var host = await FakeClient.ConnectAsync(server.Port, server.Address);
        await host.SendAsync(GameMessage.Create(MessageType.FirstContact, firstContact("Host")));
        await Record("host first contact", ("host", host));

        await host.SendAsync(GameMessage.Create(MessageType.RequestRefs, BitConverter.GetBytes(100), 1, 1));
        await Record("host asks 100 refs", ("host", host));

        var triggers = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(triggers.AsSpan(4), 10);
        await host.SendAsync(GameMessage.Create(MessageType.RequestTriggers, triggers, 1, 1));
        await Record("host asks 10 triggers", ("host", host));

        await using var joiner = await FakeClient.ConnectAsync(server.Port, server.Address);
        await joiner.SendAsync(GameMessage.Create(MessageType.FirstContact, firstContact("Joiner")));
        await Record("joiner first contact", ("host", host), ("joiner", joiner));

        await host.SendAsync(GameMessage.Create(MessageType.ChatPublic, Chat(0, "hello"), 1, 1));
        await Record("host public chat", ("host", host), ("joiner", joiner));

        await host.SendAsync(GameMessage.Create(MessageType.ChatPrivate, Chat(2, "psst"), 1, 1));
        await Record("host private chat to #2", ("host", host), ("joiner", joiner));

        await host.SendAsync(GameMessage.Create(0x016, [], 1, 1));
        await Record("host starts the game (0x016)", ("host", host), ("joiner", joiner));

        await host.SendAsync(GameMessage.Create(0x018, BitConverter.GetBytes(100), 1, 1));
        await Record("host in the world (0x018)", ("host", host), ("joiner", joiner));

        await joiner.SendAsync(GameMessage.Create(0x015, [], 2, 2));
        await joiner.SendAsync(GameMessage.Create(0x017, [], 2, 2));
        await Record("joiner starts and enters (0x015, 0x017)", ("host", host), ("joiner", joiner));

        await host.DisposeAsync();
        await Record("host disconnects", ("joiner", joiner));
    }

    private static byte[] Chat(int target, string text)
    {
        var body = new byte[0x104];
        BinaryPrimitives.WriteInt32LittleEndian(body, target);
        Encoding.Unicode.GetBytes(text, body.AsSpan(4));
        return body;
    }
}
