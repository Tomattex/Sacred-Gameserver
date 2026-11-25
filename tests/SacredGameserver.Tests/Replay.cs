using System.Diagnostics;
using System.Net;
using System.Text.Json;
using SacredGameserver.Protocol.Game;

namespace SacredGameserver.Tests;

/// <summary>Plays back the messages one client sent in a --capture recording, keeping their timing.</summary>
internal static class Replay
{
    public sealed record Sent(long Time, ushort Type, int Origin, int Sender, byte[] Body);

    public static List<Sent> Load(string path, int connection)
    {
        var sent = new List<Sent>();
        foreach (var line in File.ReadLines(path))
        {
            var row = JsonDocument.Parse(line).RootElement;
            if (row.GetProperty("c").GetInt32() != connection || row.GetProperty("d").GetString() != "in")
            {
                continue;
            }
            var m = row.GetProperty("m");
            sent.Add(new Sent(
                row.GetProperty("t").GetInt64(),
                Convert.ToUInt16(m.GetProperty("type").GetString(), 16),
                m.GetProperty("origin").GetInt32(),
                m.GetProperty("sender").GetInt32(),
                Convert.FromHexString(m.GetProperty("body").GetString()!)));
        }
        return sent;
    }

    /// <summary>Sends every message at its recorded time and returns what the server sent back, one line each.</summary>
    public static async Task<List<string>> RunAsync(IPEndPoint server, List<Sent> sent)
    {
        var log = new List<string>();
        await using var client = await FakeClient.ConnectAsync(server.Port, server.Address);
        var clock = Stopwatch.StartNew();
        var receiving = Task.Run(async () =>
        {
            while (true)
            {
                var messages = await client.ReceiveForAsync(TimeSpan.FromSeconds(3));
                lock (log)
                {
                    log.AddRange(messages.Select(m => Line(clock.ElapsedMilliseconds, "out", m.Type, m.Origin, m.Body)));
                    if (client.Closed)
                    {
                        log.Add(JsonSerializer.Serialize(new { t = clock.ElapsedMilliseconds, d = "close" }));
                        return;
                    }
                }
                if (messages.Count == 0 && clock.ElapsedMilliseconds > sent[^1].Time - sent[0].Time + 3000)
                {
                    return;
                }
            }
        });
        foreach (var m in sent)
        {
            var due = m.Time - sent[0].Time - clock.ElapsedMilliseconds;
            if (due > 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(due));
            }
            if (client.Closed)
            {
                break;
            }
            await client.SendAsync(GameMessage.Create(m.Type, m.Body, m.Origin, m.Sender));
            lock (log)
            {
                log.Add(Line(clock.ElapsedMilliseconds, "in", m.Type, m.Origin, m.Body));
            }
        }
        await receiving;
        return log;
    }

    private static string Line(long time, string direction, ushort type, int origin, ReadOnlySpan<byte> body) =>
        JsonSerializer.Serialize(new
        {
            t = time,
            d = direction,
            type = $"0x{type:X3}",
            name = MessageType.Name(type),
            origin,
            size = body.Length,
            body = Convert.ToHexString(body),
        });
}
