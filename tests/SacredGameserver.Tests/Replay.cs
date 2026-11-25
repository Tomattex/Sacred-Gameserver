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
        var clock = Stopwatch.StartNew();
        await using var client = await Listener.ConnectAsync(server, "", log, clock);
        await client.PlayAsync(sent);
        await client.DrainAsync(TimeSpan.FromSeconds(3));
        return log;
    }

    /// <summary>
    /// Plays a recording up to the client's 0x00F (its hero is in the world), then lets a second client join, start
    /// the game and ask for the world (0x1B5); returns what both got.
    /// </summary>
    public static async Task<List<string>> RunWithJoinerAsync(IPEndPoint server, List<Sent> sent, byte[] joinerContact)
    {
        var log = new List<string>();
        var clock = Stopwatch.StartNew();
        await using var host = await Listener.ConnectAsync(server, "host ", log, clock);
        await host.PlayAsync(sent.Take(sent.FindIndex(m => m.Type == MessageType.HeroInWorld) + 1).ToList());
        await Task.Delay(2000);
        await using var joiner = await Listener.ConnectAsync(server, "joiner ", log, clock);
        await joiner.SendAsync(new Sent(0, MessageType.FirstContact, 0, 0, joinerContact));
        await Task.Delay(1000);
        await joiner.SendAsync(new Sent(0, 0x015, 2, 2, []));
        await joiner.SendAsync(new Sent(0, 0x1B5, 2, 2, []));
        await Task.Delay(3000);
        await host.DrainAsync(TimeSpan.Zero);
        await joiner.DrainAsync(TimeSpan.Zero);
        return log;
    }

    private sealed class Listener : IAsyncDisposable
    {
        private readonly FakeClient _client;
        private readonly string _label;
        private readonly List<string> _log;
        private readonly Stopwatch _clock;
        private readonly CancellationTokenSource _stop = new();
        private Task _receiving = Task.CompletedTask;

        private Listener(FakeClient client, string label, List<string> log, Stopwatch clock)
        {
            _client = client;
            _label = label;
            _log = log;
            _clock = clock;
        }

        public static async Task<Listener> ConnectAsync(IPEndPoint server, string label, List<string> log, Stopwatch clock)
        {
            var listener = new Listener(await FakeClient.ConnectAsync(server.Port, server.Address), label, log, clock);
            listener._receiving = Task.Run(listener.ReceiveAsync);
            return listener;
        }

        private async Task ReceiveAsync()
        {
            while (!_stop.IsCancellationRequested && !_client.Closed)
            {
                var messages = await _client.ReceiveForAsync(TimeSpan.FromMilliseconds(500));
                lock (_log)
                {
                    _log.AddRange(messages.Select(m => Line("out", m.Type, m.Origin, m.Body)));
                    if (_client.Closed)
                    {
                        _log.Add(JsonSerializer.Serialize(new { t = _clock.ElapsedMilliseconds, d = _label + "close" }));
                    }
                }
            }
        }

        /// <summary>Sends the messages at their recorded times, relative to the first.</summary>
        public async Task PlayAsync(List<Sent> sent)
        {
            var start = _clock.ElapsedMilliseconds;
            foreach (var m in sent)
            {
                var due = m.Time - sent[0].Time - (_clock.ElapsedMilliseconds - start);
                if (due > 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(due));
                }
                if (_client.Closed)
                {
                    break;
                }
                await SendAsync(m);
            }
        }

        public async Task SendAsync(Sent m)
        {
            await _client.SendAsync(GameMessage.Create(m.Type, m.Body, m.Origin, m.Sender));
            lock (_log)
            {
                _log.Add(Line("in", m.Type, m.Origin, m.Body));
            }
        }

        /// <summary>Waits until nothing has arrived for <paramref name="quiet"/>, then stops listening.</summary>
        public async Task DrainAsync(TimeSpan quiet)
        {
            var count = -1;
            while (quiet > TimeSpan.Zero && !_client.Closed)
            {
                int now;
                lock (_log)
                {
                    now = _log.Count;
                }
                if (now == count)
                {
                    break;
                }
                count = now;
                await Task.Delay(quiet);
            }
            await _stop.CancelAsync();
            await _receiving;
        }

        private string Line(string direction, ushort type, int origin, ReadOnlySpan<byte> body) =>
            JsonSerializer.Serialize(new
            {
                t = _clock.ElapsedMilliseconds,
                d = _label + direction,
                type = $"0x{type:X3}",
                name = MessageType.Name(type),
                origin,
                size = body.Length,
                body = Convert.ToHexString(body),
            });

        public async ValueTask DisposeAsync()
        {
            if (!_stop.IsCancellationRequested)
            {
                await _stop.CancelAsync();
                await _receiving;
            }
            await _client.DisposeAsync();
        }
    }
}
