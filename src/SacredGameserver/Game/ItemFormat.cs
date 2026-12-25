using System.Buffers.Binary;

namespace SacredGameserver.Game;

/// <summary>
/// An item object in network format (0x41E170, the data of its create and update messages) turned into save format
/// (0x41DE30). Network: cObject 41 bytes, cObject3D 80 bytes (from 0xF00DFACE), 0xBAADC0DE, u16 n, n modifiers of
/// 130 bytes, the base of 130, u32 0, 0xBAADC0DE. Save: cObject 55 bytes, cObject3D 192 bytes, 0xBAADC0DE, u8 n,
/// the modifiers, the base, u32 0, u32 0, 0xBAADC0DE. Items of one subclass (0x421C60) add the same 20-byte tail
/// (0xBAADF00D ...) in both.
/// </summary>
public static class ItemFormat
{
    private const uint Magic = 0xBAADC0DE;
    private const int ModifierSize = 130;
    private const int NetObject = 41;
    private const int NetObject3D = 80;

    /// <summary>
    /// The save format of an item's network data; null if the data isn't an item. <paramref name="wearer"/> is the
    /// creature that has it equipped, 0 for none.
    /// </summary>
    public static byte[]? ToSave(ReadOnlySpan<byte> net, int wearer)
    {
        var tail = NetObject + NetObject3D;
        if (net.Length < tail + 6 || BinaryPrimitives.ReadUInt32LittleEndian(net[tail..]) != Magic)
        {
            return null;
        }
        var count = BinaryPrimitives.ReadUInt16LittleEndian(net[(tail + 4)..]);
        var modifiers = tail + 6;
        var end = modifiers + (count + 1) * ModifierSize + 8;
        if (count > 255 || net.Length < end || BinaryPrimitives.ReadUInt32LittleEndian(net[(end - 4)..]) != Magic)
        {
            return null;
        }
        var subclassTail = net[end..];
        var save = new byte[55 + 192 + 5 + (count + 1) * ModifierSize + 12 + subclassTail.Length];
        var s = save.AsSpan();

        // cObject: magic, three bytes of update-manager registration (0x82, 1, 0x40), ref, type, flags, sector, x,
        // y, layer, +0x28, +0x2C (the wearer), +0x30, +0x34, +0x38, +0x39 (the owner), +0x3C.
        net[..4].CopyTo(s);
        s[4] = 0x82;
        s[5] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(s[6..], 0x40);
        net.Slice(4, 23).CopyTo(s[10..]);
        net.Slice(27, 4).CopyTo(s[33..]);
        BinaryPrimitives.WriteInt32LittleEndian(s[37..], wearer);
        net.Slice(31, 10).CopyTo(s[45..]);
        s[50] = HeroRecord.SavedSlot;

        // cObject3D: +0x64, +0xF0, +0x60, +0x68, +0x6C, +0x5C (0), +0x70, +0xB4, +0xC0, +0xCC (zeros), +0xD8, +0xE4,
        // +0x94, +0x96, +0xB0 and 88 bytes of animation state (zeros); the network's +0x98 is not saved.
        var o3 = s[55..];
        var n3 = net[(NetObject + 4)..];
        n3[..20].CopyTo(o3);
        n3.Slice(20, 12).CopyTo(o3[24..]);
        n3.Slice(32, 24).CopyTo(o3[72..]);
        n3.Slice(56, 8).CopyTo(o3[96..]);

        var t = s[(55 + 192)..];
        BinaryPrimitives.WriteUInt32LittleEndian(t, Magic);
        t[4] = (byte)count;
        net.Slice(modifiers, (count + 1) * ModifierSize).CopyTo(t[5..]);
        BinaryPrimitives.WriteUInt32LittleEndian(t[(5 + (count + 1) * ModifierSize + 8)..], Magic);
        subclassTail.CopyTo(t[(5 + (count + 1) * ModifierSize + 12)..]);
        return save;
    }
}
