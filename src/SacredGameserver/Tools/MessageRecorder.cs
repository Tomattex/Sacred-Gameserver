using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SacredGameserver.Protocol.Game;

namespace SacredGameserver.Tools;

/// <summary>Writes game messages as JSON lines: time, connection, direction and the decoded message.</summary>
public sealed class MessageRecorder : IAsyncDisposable
{
    private readonly StreamWriter _writer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Lock _lock = new();

    public MessageRecorder(string path)
    {
        _writer = new StreamWriter(path, append: false, new UTF8Encoding(false));
    }

    public void Message(int connection, string direction, GameMessage m) => Record(connection, direction, new
    {
        type = $"0x{m.Type:X3}",
        name = MessageType.Name(m.Type),
        origin = m.Origin,
        sender = m.Sender,
        seq = m.Sequence,
        size = m.Body.Length,
        body = Convert.ToHexString(m.Body),
    });

    public void Record(int connection, string direction, object? data)
    {
        var line = JsonSerializer.Serialize(new { t = _clock.ElapsedMilliseconds, c = connection, d = direction, m = data });
        lock (_lock)
        {
            _writer.WriteLine(line);
            _writer.Flush();
        }
    }

    public async ValueTask DisposeAsync() => await _writer.DisposeAsync().ConfigureAwait(false);
}
