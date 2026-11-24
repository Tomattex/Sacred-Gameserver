using System.Buffers.Binary;

namespace SacredGameserver.Protocol.TinCat;

/// <summary>Message kinds of the TinCat kernel (the header's <see cref="TinCatHeader.Type"/>).</summary>
public enum TinCatMessageType : uint
{
    TimeSync = 1,
    CustomData = 2,
    LogMeOn = 3,
    LogMeOff = 4,
    LogOnAccepted = 5,
    LogOffAccepted = 6,
    StayingAlive = 11,
}

/// <summary>
/// The 28-byte header in front of every TinCat message on the TCP stream. All fields are little-endian.
/// </summary>
public readonly record struct TinCatHeader(
    uint Source,
    uint Destination,
    TinCatMessageType Type,
    uint Reserved,
    int Length,
    uint Checksum)
{
    public const int Size = 28;
    public const uint Magic = 0xDABAFBEF;

    /// <summary>The sender id a TinCat server uses for its own messages.</summary>
    public const uint ServerId = 0xEFFFFFCC;

    /// <summary>The destination of a logon request, before the client has an id.</summary>
    public const uint LogOnDestination = 0xEFFFFFEE;

    public static bool TryRead(ReadOnlySpan<byte> data, out TinCatHeader header)
    {
        header = default;
        if (data.Length < Size || BinaryPrimitives.ReadUInt32LittleEndian(data) != Magic)
        {
            return false;
        }
        header = new TinCatHeader(
            BinaryPrimitives.ReadUInt32LittleEndian(data[4..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[8..]),
            (TinCatMessageType)BinaryPrimitives.ReadUInt32LittleEndian(data[12..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[16..]),
            BinaryPrimitives.ReadInt32LittleEndian(data[20..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[24..]));
        return true;
    }

    public void Write(Span<byte> destination)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(destination, Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[4..], Source);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[8..], Destination);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[12..], (uint)Type);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[16..], Reserved);
        BinaryPrimitives.WriteInt32LittleEndian(destination[20..], Length);
        BinaryPrimitives.WriteUInt32LittleEndian(destination[24..], Checksum);
    }
}
