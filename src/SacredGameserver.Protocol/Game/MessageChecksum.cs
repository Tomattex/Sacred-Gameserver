namespace SacredGameserver.Protocol.Game;

/// <summary>
/// The rolling checksum Sacred puts on game messages and packed message blocks (gameserver.exe 0x491500).
/// Bytes are shifted into a 32-bit accumulator; every fourth byte folds it into the running state.
/// </summary>
public static class MessageChecksum
{
    public static uint Compute(ReadOnlySpan<byte> data)
    {
        uint state = 0x6F60093A;
        uint key = 0x3EF05ADB;
        uint acc = 0;
        var count = 0;
        foreach (var b in data)
        {
            acc = (acc << 8) | b;
            if (++count == 4)
            {
                key ^= acc;
                count = 0;
                state ^= key;
                key += 0x63FE53BA;
            }
        }
        return state ^ acc;
    }
}
