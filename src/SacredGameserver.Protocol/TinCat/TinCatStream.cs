namespace SacredGameserver.Protocol.TinCat;

public sealed record TinCatFrame(TinCatHeader Header, byte[] Body);

public sealed class TinCatProtocolException(string message) : Exception(message);

/// <summary>
/// Reads and writes TinCat messages on a byte stream (the TCP connection). Writes are serialized; header and body go
/// out in one write so a lost segment can't delay the header alone.
/// </summary>
public sealed class TinCatStream(Stream stream, int maxBodySize = 4 * 1024 * 1024) : IAsyncDisposable
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly byte[] _headerBuffer = new byte[TinCatHeader.Size];

    public Stream Inner => stream;

    /// <summary>Returns null at the end of the stream.</summary>
    public async ValueTask<TinCatFrame?> ReadAsync(CancellationToken cancellationToken)
    {
        if (!await FillAsync(_headerBuffer, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }
        if (!TinCatHeader.TryRead(_headerBuffer, out var header))
        {
            throw new TinCatProtocolException("bad magic");
        }
        if (header.Length < 0 || header.Length > maxBodySize)
        {
            throw new TinCatProtocolException($"body length {header.Length} out of range");
        }
        var body = new byte[header.Length];
        if (!await FillAsync(body, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }
        if (TinCatCrc.Compute(body) != header.Checksum)
        {
            throw new TinCatProtocolException($"checksum mismatch on {header.Type}");
        }
        return new TinCatFrame(header, body);
    }

    public ValueTask WriteAsync(uint source, uint destination, TinCatMessageType type, ReadOnlyMemory<byte> body,
        CancellationToken cancellationToken) =>
        WriteAsync(new TinCatHeader(source, destination, type, 0, body.Length, TinCatCrc.Compute(body.Span)), body, cancellationToken);

    /// <summary>Writes a frame with the header as given (a proxy forwarding it unchanged).</summary>
    public async ValueTask WriteAsync(TinCatHeader header, ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        var frame = new byte[TinCatHeader.Size + body.Length];
        header.Write(frame);
        body.Span.CopyTo(frame.AsSpan(TinCatHeader.Size));
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async ValueTask<bool> FillAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer[read..], cancellationToken).ConfigureAwait(false);
            if (n == 0)
            {
                if (read == 0)
                {
                    return false;
                }
                throw new EndOfStreamException();
            }
            read += n;
        }
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        await stream.DisposeAsync().ConfigureAwait(false);
        _writeLock.Dispose();
    }
}
