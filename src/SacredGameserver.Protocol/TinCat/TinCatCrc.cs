namespace SacredGameserver.Protocol.TinCat;

/// <summary>
/// The payload checksum of a TinCat message: CRC-32 with the reflected polynomial 0xEDB88320,
/// but seeded with 0 and without the final inversion (tincat2.dll 0x1000EA10).
/// </summary>
public static class TinCatCrc
{
    private static readonly uint[] Table = BuildTable();

    public static uint Compute(ReadOnlySpan<byte> data)
    {
        uint crc = 0;
        foreach (var b in data)
        {
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }
        return crc;
    }

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var bit = 0; bit < 8; bit++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }
            table[i] = c;
        }
        return table;
    }
}
