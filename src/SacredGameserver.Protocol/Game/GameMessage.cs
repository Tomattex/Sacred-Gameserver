using System.Buffers.Binary;

namespace SacredGameserver.Protocol.Game;

/// <summary>
/// A game message: a 16-byte header and its body. Several messages are concatenated in one packed block.
/// <code>
/// +0x00 u32  bits 0..21 total length (header + body), bits 22..26 the sending player's slot,
///            bits 27..31 the origin (1..16 a player, 0x11 the server)
/// +0x04 u32  <see cref="MessageChecksum"/> of the whole message with +0x04 and +0x08 zeroed
/// +0x08 u16  per-connection sequence number, stamped by the sender when the message is flushed
/// +0x0A u32  'LH20'
/// +0x0E u16  message type
/// </code>
/// </summary>
public readonly struct GameMessage
{
    public const int HeaderSize = 16;
    public const int MaxLength = 0x3FFFFF;
    public const uint Magic = 0x3032484C; // "LH20"
    public const int ServerOrigin = 0x11;

    private readonly ReadOnlyMemory<byte> _data;

    public GameMessage(ReadOnlyMemory<byte> data)
    {
        _data = data;
    }

    public ReadOnlyMemory<byte> Data => _data;
    public ReadOnlySpan<byte> Span => _data.Span;
    public ReadOnlySpan<byte> Body => _data.Span[HeaderSize..];

    private uint Word0 => BinaryPrimitives.ReadUInt32LittleEndian(_data.Span);
    public int Length => (int)(Word0 & MaxLength);
    public int Sender => (int)((Word0 >> 22) & 0x1F);
    public int Origin => (int)(Word0 >> 27);
    public uint Checksum => BinaryPrimitives.ReadUInt32LittleEndian(_data.Span[4..]);
    public ushort Sequence => BinaryPrimitives.ReadUInt16LittleEndian(_data.Span[8..]);
    public ushort Type => BinaryPrimitives.ReadUInt16LittleEndian(_data.Span[0xE..]);

    public bool ChecksumValid => ComputeChecksum(_data.Span) == Checksum;

    public static uint ComputeChecksum(ReadOnlySpan<byte> message)
    {
        Span<byte> copy = message.Length <= 1024 ? stackalloc byte[message.Length] : new byte[message.Length];
        message.CopyTo(copy);
        copy[4..10].Clear();
        return MessageChecksum.Compute(copy);
    }

    /// <summary>Builds a message the way the server does (0x4EA540): sequence 0, checksum filled in.</summary>
    public static byte[] Create(ushort type, ReadOnlySpan<byte> body, int origin = ServerOrigin, int sender = 0)
    {
        var length = HeaderSize + body.Length;
        if (length > MaxLength)
        {
            throw new ArgumentException($"Message body of {body.Length} bytes is too large.", nameof(body));
        }
        var message = new byte[length];
        BinaryPrimitives.WriteUInt32LittleEndian(message, (uint)length | (uint)(sender & 0x1F) << 22 | (uint)origin << 27);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(0xA), Magic);
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(0xE), type);
        body.CopyTo(message.AsSpan(HeaderSize));
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(4), MessageChecksum.Compute(message));
        return message;
    }

    /// <summary>Sets the sequence number; it is not covered by the checksum.</summary>
    public static void StampSequence(Span<byte> message, ushort sequence) =>
        BinaryPrimitives.WriteUInt16LittleEndian(message[8..], sequence);

    /// <summary>Splits a plain block into its messages. Stops at the first malformed length.</summary>
    public static IEnumerable<GameMessage> Split(ReadOnlyMemory<byte> block)
    {
        var offset = 0;
        while (block.Length - offset >= HeaderSize)
        {
            var length = (int)(BinaryPrimitives.ReadUInt32LittleEndian(block.Span[offset..]) & MaxLength);
            if (length < HeaderSize || length > block.Length - offset)
            {
                yield break;
            }
            yield return new GameMessage(block.Slice(offset, length));
            offset += length;
        }
    }
}
