using System.Buffers.Binary;
using System.IO.Compression;

namespace SacredGameserver.Game;

/// <summary>
/// A hero's savegame (.pax), as the game writes it (ItemDataMgr::saveHero 0x46E7E0, unused in gameserver.exe; the
/// client's 0x604BE0) and reads it (0x46FAD0): a 0x100-byte header ('A','M','H', the object format version at +3,
/// the number of entries at +4), a table of 12-byte entries {u32 type, i32 offset, i32 length} and the chunks in
/// table order. Some chunk types are zlib-packed behind {u32 0xBAADC0DE, i32 packed length, 24 zero bytes}, their
/// table length being the plain one.
/// </summary>
public sealed class Savegame
{
    public const int HeroSelf = 0xC7;
    public const int Inventory = 0xCA;
    public const int Inventory2 = 0xCB;
    public const int HeroItems = 0xC8;
    public const int Preview = 0xC3;
    public const int HeroData3 = 0xC4;
    public const int HeroMap = 0xCD;
    public const int HeroStats = 0xCE;

    private const int HeaderSize = 0x100;
    private const int EntrySize = 12;
    private const uint ZipMagic = 0xBAADC0DE;
    private const int ZipHeaderSize = 32;

    // Packed chunk types (plain type -> packed type at 0x52FE88: 0xC0 -> 0xC7, 0xC2 -> 0xC8, ...).
    private static readonly HashSet<int> Packed = [HeroSelf, HeroItems, Inventory, Inventory2, HeroMap];

    private readonly byte[] _header;
    private readonly List<Chunk> _chunks;

    private Savegame(byte[] header, List<Chunk> chunks)
    {
        _header = header;
        _chunks = chunks;
    }

    /// <summary>A chunk: its type, its plain data, and the length its table entry gives.</summary>
    private sealed record Chunk(int Type, byte[] Data, int TableLength);

    /// <summary>Reads a savegame; null if it isn't one.</summary>
    public static Savegame? Parse(ReadOnlySpan<byte> file)
    {
        if (file.Length < HeaderSize || file[0] != 'A' || file[1] != 'M' || file[2] != 'H')
        {
            return null;
        }
        var count = BinaryPrimitives.ReadInt32LittleEndian(file[4..]);
        if (count is < 0 or > 64 || file.Length < HeaderSize + count * EntrySize)
        {
            return null;
        }
        var entries = new (int Type, int Offset, int Length)[count];
        for (var i = 0; i < count; i++)
        {
            var e = file[(HeaderSize + i * EntrySize)..];
            entries[i] = (BinaryPrimitives.ReadInt32LittleEndian(e), BinaryPrimitives.ReadInt32LittleEndian(e[4..]),
                BinaryPrimitives.ReadInt32LittleEndian(e[8..]));
        }
        var chunks = new List<Chunk>(count);
        try
        {
            foreach (var (type, offset, length) in entries)
            {
                if (type == 0)
                {
                    chunks.Add(new Chunk(0, [], 0));
                }
                else if (Packed.Contains(type))
                {
                    if (BinaryPrimitives.ReadUInt32LittleEndian(file[offset..]) != ZipMagic)
                    {
                        return null;
                    }
                    var packed = BinaryPrimitives.ReadInt32LittleEndian(file[(offset + 4)..]);
                    var data = Inflate(file.Slice(offset + ZipHeaderSize, packed));
                    chunks.Add(new Chunk(type, data, data.Length));
                }
                else
                {
                    // A plain chunk runs to the next chunk: 0xC4's entry says 0x22C, but only 0x40 bytes follow.
                    var end = entries.Where(e => e.Type != 0 && e.Offset > offset).Select(e => e.Offset).DefaultIfEmpty(file.Length).Min();
                    chunks.Add(new Chunk(type, file[offset..end].ToArray(), length));
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or InvalidDataException)
        {
            return null;
        }
        return new Savegame(file[..HeaderSize].ToArray(), chunks);
    }

    /// <summary>A chunk's plain data, null if the savegame has none of that type.</summary>
    public byte[]? this[int type]
    {
        get => _chunks.FirstOrDefault(c => c.Type == type)?.Data;
        set
        {
            var i = _chunks.FindIndex(c => c.Type == type);
            if (i < 0)
            {
                throw new KeyNotFoundException($"no chunk 0x{type:X2}");
            }
            var old = _chunks[i];
            _chunks[i] = old with { Data = value ?? [], TableLength = Packed.Contains(type) ? (value ?? []).Length : old.TableLength };
        }
    }

    /// <summary>The file, chunks packed with zlib at its highest level as the game does (0x470750).</summary>
    public byte[] ToArray()
    {
        using var file = new MemoryStream();
        file.Write(_header);
        file.Write(new byte[_chunks.Count * EntrySize]);
        var table = new byte[_chunks.Count * EntrySize];
        for (var i = 0; i < _chunks.Count; i++)
        {
            var c = _chunks[i];
            if (c.Type == 0)
            {
                continue;
            }
            var entry = table.AsSpan(i * EntrySize);
            BinaryPrimitives.WriteInt32LittleEndian(entry, c.Type);
            BinaryPrimitives.WriteInt32LittleEndian(entry[4..], (int)file.Position);
            BinaryPrimitives.WriteInt32LittleEndian(entry[8..], c.TableLength);
            if (Packed.Contains(c.Type))
            {
                var packed = Deflate(c.Data);
                var header = new byte[ZipHeaderSize];
                BinaryPrimitives.WriteUInt32LittleEndian(header, ZipMagic);
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), packed.Length);
                file.Write(header);
                file.Write(packed);
            }
            else
            {
                file.Write(c.Data);
            }
        }
        var bytes = file.ToArray();
        table.CopyTo(bytes, HeaderSize);
        return bytes;
    }

    public static byte[] Deflate(ReadOnlySpan<byte> data)
    {
        using var packed = new MemoryStream();
        using (var z = new ZLibStream(packed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            z.Write(data);
        }
        return packed.ToArray();
    }

    public static byte[] Inflate(ReadOnlySpan<byte> data)
    {
        using var z = new ZLibStream(new MemoryStream(data.ToArray()), CompressionMode.Decompress);
        using var plain = new MemoryStream();
        z.CopyTo(plain);
        return plain.ToArray();
    }
}
