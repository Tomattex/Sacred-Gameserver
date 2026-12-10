using System.Net.Sockets;
using System.Text;
using SacredGameserver.Logging;

namespace SacredGameserver.Control;

/// <summary>
/// A Unix socket for the operator's commands while the server runs as a service (--control): one command line per
/// connection, answered with its output. Access is the socket file's permissions; the default umask leaves it to
/// its owner and root.
/// </summary>
public sealed class ControlSocket : IAsyncDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly string _path;
    private readonly Func<string, Task<string>> _execute;
    private readonly Socket _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    private readonly CancellationTokenSource _cts = new();
    private Task? _accept;

    public ControlSocket(string path, Func<string, Task<string>> execute)
    {
        _path = path;
        _execute = execute;
    }

    public void Start()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        // A socket file left by a server that crashed would make the bind fail.
        File.Delete(_path);
        _listener.Bind(new UnixDomainSocketEndPoint(_path));
        _listener.Listen(4);
        _accept = AcceptLoopAsync(_cts.Token);
        Log.Info($"Control socket at {_path}");
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await _listener.AcceptAsync(token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }
            _ = ServeAsync(client, token);
        }
    }

    private async Task ServeAsync(Socket client, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            await using var stream = new NetworkStream(client, ownsSocket: true);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var line = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            if (line is null)
            {
                return;
            }
            Log.Info($"Control: {line}");
            var output = await _execute(line).WaitAsync(timeout.Token).ConfigureAwait(false);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(output + "\n"), timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException)
        {
        }
    }

    /// <summary>Sends one command to a running server and returns its answer (sacred-gameserver ctl).</summary>
    public static async Task<string> SendAsync(string path, string command, CancellationToken token)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), token).ConfigureAwait(false);
        await using var stream = new NetworkStream(socket);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(command + "\n"), token).ConfigureAwait(false);
        socket.Shutdown(SocketShutdown.Send);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return (await reader.ReadToEndAsync(token).ConfigureAwait(false)).TrimEnd('\n');
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener.Dispose();
        if (_accept is not null)
        {
            await _accept.ConfigureAwait(false);
        }
        try
        {
            File.Delete(_path);
        }
        catch (IOException)
        {
        }
        _cts.Dispose();
    }
}
