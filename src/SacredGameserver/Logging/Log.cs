using System.Text;
using System.Threading.Channels;

namespace SacredGameserver.Logging;

public enum LogLevel
{
    Trace,
    Debug,
    Info,
    Warning,
    Error,
}

/// <summary>
/// Minimal asynchronous logger: lines go to the console and optionally to a file from a background writer, so the
/// game loop never blocks on I/O.
/// </summary>
public static class Log
{
    private static readonly Channel<string> Lines = Channel.CreateUnbounded<string>(
        new UnboundedChannelOptions { SingleReader = true });
    private static Task? _writer;
    private static StreamWriter? _file;
    private static bool _consoleGone;

    public static LogLevel MinimumLevel { get; set; } = LogLevel.Info;

    public static void Start(string? filePath)
    {
        if (filePath is not null)
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
            if (dir is not null)
            {
                Directory.CreateDirectory(dir);
            }
            _file = new StreamWriter(filePath, append: true, new UTF8Encoding(false)) { AutoFlush = false };
        }
        _writer = Task.Run(WriteLoopAsync);
    }

    public static async Task StopAsync()
    {
        Lines.Writer.TryComplete();
        if (_writer is not null)
        {
            await _writer.ConfigureAwait(false);
        }
        if (_file is not null)
        {
            await _file.DisposeAsync().ConfigureAwait(false);
        }
    }

    public static bool IsEnabled(LogLevel level) => level >= MinimumLevel;

    public static void Trace(string message) => Write(LogLevel.Trace, message);
    public static void Debug(string message) => Write(LogLevel.Debug, message);
    public static void Info(string message) => Write(LogLevel.Info, message);
    public static void Warning(string message) => Write(LogLevel.Warning, message);
    public static void Error(string message) => Write(LogLevel.Error, message);
    public static void Error(string message, Exception ex) => Write(LogLevel.Error, $"{message}: {ex}");

    public static void Write(LogLevel level, string message)
    {
        if (level < MinimumLevel)
        {
            return;
        }
        var tag = level switch
        {
            LogLevel.Trace => "TRC",
            LogLevel.Debug => "DBG",
            LogLevel.Info => "INF",
            LogLevel.Warning => "WRN",
            _ => "ERR",
        };
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {tag} {message}";
        if (_writer is null)
        {
            Console.WriteLine(line);
            return;
        }
        Lines.Writer.TryWrite(line);
    }

    /// <summary>A terminal can go away under a running server; the file still gets every line then.</summary>
    private static void WriteToConsole(string line)
    {
        if (_consoleGone)
        {
            return;
        }
        try
        {
            Console.WriteLine(line);
        }
        catch (IOException)
        {
            _consoleGone = true;
        }
    }

    private static async Task WriteLoopAsync()
    {
        var reader = Lines.Reader;
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (reader.TryRead(out var line))
            {
                WriteToConsole(line);
                _file?.WriteLine(line);
            }
            if (_file is not null)
            {
                await _file.FlushAsync().ConfigureAwait(false);
            }
        }
    }
}
