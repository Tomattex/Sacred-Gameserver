using System.Buffers.Binary;
using SacredGameserver.Game;

namespace SacredGameserver.Tests;

public class WorldCacheTests
{
    private static byte[] Body(int reference, int type, byte extra = 0)
    {
        var body = new byte[12];
        BitConverter.GetBytes(reference).CopyTo(body, 0);
        BitConverter.GetBytes(type).CopyTo(body, 4);
        body[8] = extra;
        return body;
    }

    [Fact]
    public void UpdateOfAnUnknownObjectBecomesACreate()
    {
        var world = new WorldCache();
        Assert.Equal(WorldCache.Create, world.Record(1, WorldCache.Update, Body(5000, 3)));
        Assert.Equal(WorldCache.CreatePos, world.Record(1, WorldCache.UpdatePos, Body(5001, 3)));
        Assert.Equal(2, world.Count);
    }

    [Fact]
    public void ObjectsAreListedByOwnerAndKeepTheirEquipment()
    {
        var world = new WorldCache();
        world.Record(2, WorldCache.Create, Body(2, 1));
        world.Record(2, WorldCache.Create, Body(300, 50));
        world.Record(3, WorldCache.Create, Body(301, 50));
        Assert.Equal([2, 300], world.OwnedBy(2));

        world.Equip(300, 4, 301);
        Assert.Equal(301, world.EquipmentOf(300)[4]);
        // Only what heroes wear counts.
        Assert.Equal(0, world.EquippedBy(301));
        world.Equip(2, 1, 301);
        Assert.Equal(2, world.EquippedBy(301));
        world.Unequip(2, 1, 999);
        Assert.Equal(301, world.EquipmentOf(2)[1]);
        world.Unequip(2, 1, 0);
        Assert.Equal(0, world.EquippedBy(301));
    }

    /// <summary>An item's network data: header, 3D part, no modifiers, the base record, the inventory that holds it.</summary>
    internal static byte[] Item(int reference, int type, uint flags, int owner, int holder, ushort message = WorldCache.Create)
    {
        var data = new byte[127 + 130 + 8];
        var d = data.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(d, 0xFEEDF00D);
        BinaryPrimitives.WriteInt32LittleEndian(d[4..], reference);
        BinaryPrimitives.WriteInt32LittleEndian(d[8..], type);
        BinaryPrimitives.WriteUInt32LittleEndian(d[12..], flags);
        d[36] = (byte)owner;
        BinaryPrimitives.WriteUInt32LittleEndian(d[41..], 0xF00DFACE);
        BinaryPrimitives.WriteUInt32LittleEndian(d[121..], 0xBAADC0DE);
        BinaryPrimitives.WriteInt32LittleEndian(d[257..], holder);
        BinaryPrimitives.WriteUInt32LittleEndian(d[261..], 0xBAADC0DE);
        return [.. BitConverter.GetBytes(reference), .. BitConverter.GetBytes(type),
            .. new byte[WorldCache.HasPosition(message) ? 16 : 0], .. data];
    }

    [Fact]
    public void ObjectsAreWrittenAsTheOriginalDoes()
    {
        var world = new WorldCache();
        world.Record(1, WorldCache.Create, Item(300, 1757, 0x212, owner: 3, holder: 5));
        // The owner and the inventory come from the data; a client can't mark an object as destroyed.
        Assert.Equal(3, world.OwnerOf(300));
        Assert.Equal(5, world.HolderOf(300));
        Assert.Equal(0u, world.Flags(300)!.Value & WorldCache.Destroyed);

        world.SetOwner(300, 2);
        var body = world.PlainBody(300)!.AsSpan(8);
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(body[12..]));
        Assert.Equal(2, body[36]);
        Assert.Equal(4, body[105]);
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(body[257..]));

        // A _POS create puts the object in the world whatever its flags say.
        world.Record(1, WorldCache.CreatePos, Item(301, 1757, 2, owner: 0, holder: 99, WorldCache.CreatePos));
        Assert.Equal(1, world.OwnerOf(301));
        Assert.Equal(0, world.HolderOf(301));
        Assert.Equal(0x400000u, BinaryPrimitives.ReadUInt32LittleEndian(world.PlainBody(301).AsSpan(8 + 12)));
    }

    private static byte[] CreatureData(int reference)
    {
        var data = new byte[533];
        BinaryPrimitives.WriteUInt32LittleEndian(data, 0xFEEDF00D);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), reference);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), 261);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(41), 0xF00DFACE);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(121), 0xC0DEF00D);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(445), 0xDEADBEEF);
        return data;
    }

    [Fact]
    public void AFallenItemLiesWhereItLanded()
    {
        var world = new WorldCache();
        world.Record(1, WorldCache.Create, Item(300, 1712, 0x402, owner: 1, holder: 0));
        float At(int offset) => BinaryPrimitives.ReadSingleLittleEndian(world.PlainBody(300).AsSpan(8 + offset));

        world.TakeOff(300);
        world.ChangeFlags(300, 0, WorldCache.Ethereal);
        Assert.Equal(0x100000u, world.Flags(300));
        world.Land(300, 178706, 139472, 0, 2655, -173.9f);
        Assert.Equal((178706, 139472), world.Position(300));
        // 0x200: landed. Its direction as the original turns it.
        Assert.Equal(0x200u, BinaryPrimitives.ReadUInt32LittleEndian(world.PlainBody(300).AsSpan(8 + 12)));
        Assert.Equal([-0.6746588f, 0.4370448f, 0], [At(65), At(69), At(73)], (a, b) => Math.Abs(a - b) < 1e-5);

        // Potions, effects and arrows don't fly.
        Assert.All(new uint[] { 1712, 2602, 5135 }, t => Assert.True(ObjectTypes.CanFly(t)));
        Assert.All(new uint[] { 5171, 5380, 768, 3074 }, t => Assert.False(ObjectTypes.CanFly(t)));
    }

    [Fact]
    public void FightsChangeTheCreaturesCopy()
    {
        var data = CreatureData(400);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(18), 1000);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(22), 2000);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(453), 100);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(457), 100);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(473), 10);
        var world = new WorldCache();
        world.Record(1, WorldCache.Create, [.. BitConverter.GetBytes(400), .. BitConverter.GetBytes(261), .. data]);
        int At(int offset) => BinaryPrimitives.ReadInt32LittleEndian(world.PlainBody(400).AsSpan(8 + offset));

        world.SetHealth(400, 60);
        world.SetHealth(400, 100);
        world.AddExperience(400, 5);
        Assert.Equal([60, 15], [At(457), At(473)]);

        // Of a path's flags only 0x800 counts, and it starts where the copy was; an attack ends it.
        var path = new byte[44 + 16];
        BinaryPrimitives.WriteInt32LittleEndian(path, 400);
        BinaryPrimitives.WriteInt32LittleEndian(path.AsSpan(32), 0x80800);
        BinaryPrimitives.WriteInt32LittleEndian(path.AsSpan(40), 2);
        BinaryPrimitives.WriteInt32LittleEndian(path.AsSpan(44), 1010);
        BinaryPrimitives.WriteInt32LittleEndian(path.AsSpan(52), 3000);
        world.SetMovement(0x161, path);
        Assert.Equal([0x800, 1000, 2000, 3000, 2], [At(217), At(272), At(276), At(280), At(404)]);
        world.SetMovement(0x17C, path.AsSpan(0, 32));
        Assert.Equal(0, At(404));

        world.MarkDead(400);
        Assert.Equal([2, 0], [At(105) & 2, At(457)]);
    }

    [Fact]
    public void PartialUpdatesChangeTheCreaturesCopy()
    {
        var data = CreatureData(400);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(125 + 4), 77);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(523), 9);
        var world = new WorldCache();
        world.Record(1, WorldCache.Create, [.. BitConverter.GetBytes(400), .. BitConverter.GetBytes(261), .. data]);
        Assert.Equal(77, world.EquipmentOf(400)[1]);
        Assert.Equal((9, false), world.RiderOf(400));

        var change = new byte[12 + 71];
        BinaryPrimitives.WriteInt32LittleEndian(change, 400);
        change.AsSpan(12).Fill(0xFF);
        BinaryPrimitives.WriteInt32LittleEndian(change.AsSpan(12 + 20), 160000);
        BinaryPrimitives.WriteInt32LittleEndian(change.AsSpan(12 + 32), 6);
        world.Change(0x11A, change);
        world.Unequip(400, 1, 0);
        var body = world.PlainBody(400)!.AsSpan(8);
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(body[129..]));
        Assert.Equal(160000, BinaryPrimitives.ReadInt32LittleEndian(body[221..]));
        Assert.Equal(6, world.MasterOf(400));
        // Bits the original keeps from its own copy.
        Assert.Equal(~0x44000000u, BinaryPrimitives.ReadUInt32LittleEndian(body[205..]));
        Assert.Equal(~0xE2009Cu, BinaryPrimitives.ReadUInt32LittleEndian(body[217..]));
        Assert.Equal(0xD408, BinaryPrimitives.ReadUInt16LittleEndian(body[250..]));
        Assert.Equal(0, body[272]);

        world.EndProtection(400);
        Assert.Equal(~0xEA009Cu, BinaryPrimitives.ReadUInt32LittleEndian(world.PlainBody(400).AsSpan(8 + 217)));
    }

    [Fact]
    public void DestroyRemovesTheObject()
    {
        var world = new WorldCache();
        world.Record(1, WorldCache.Create, Body(42, 1));
        world.Record(1, WorldCache.Destroy, Body(42, 1));
        Assert.Equal(0, world.Count);
    }
}
