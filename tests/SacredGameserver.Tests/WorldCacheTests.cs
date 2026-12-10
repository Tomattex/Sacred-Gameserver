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
    public void SnapshotHasCreateThenLatestUpdate()
    {
        var world = new WorldCache();
        world.Record(1, WorldCache.CreatePos, Body(100, 7));
        world.Record(1, WorldCache.UpdatePos, Body(100, 7, 1));
        world.Record(2, WorldCache.UpdatePos, Body(100, 7, 2));

        var snapshot = world.Snapshot().ToList();
        Assert.Equal(2, snapshot.Count);
        Assert.Equal(WorldCache.CreatePos, snapshot[0].Type);
        Assert.Equal(WorldCache.UpdatePos, snapshot[1].Type);
        Assert.Equal(2, snapshot[1].Body[8]);
        Assert.Equal(2, snapshot[1].Owner);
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
        world.Record(2, WorldCache.Create, Body(2, 1));
        Assert.Equal(301, world.EquipmentOf(2)[1]);
        world.Unequip(2, 1, 999);
        Assert.Equal(301, world.EquipmentOf(2)[1]);
        world.Unequip(2, 1, 0);
        Assert.Equal(0, world.EquippedBy(301));
    }

    [Fact]
    public void DestroyRemovesTheObject()
    {
        var world = new WorldCache();
        world.Record(1, WorldCache.Create, Body(42, 1));
        world.Record(1, WorldCache.Destroy, Body(42, 1));
        Assert.Empty(world.Snapshot());
    }
}
