using System.Buffers.Binary;
using System.Text;
using SacredGameserver.Game;

namespace SacredGameserver.Tests;

public class WorldStateTests
{
    private static WorldState Uploaded()
    {
        var state = new WorldState();
        Assert.True(state.Read(0x1B1, new byte[40 + 0x80 + 0x2198 + 0x1800], out _));
        Assert.True(state.Read(0x1B2, new byte[40], out _));
        Assert.True(state.Read(0x1B3, new byte[40], out _));
        Assert.True(state.Read(0x1B4, new byte[40], out _));
        return state;
    }

    private static byte[] Body(params object[] parts)
    {
        var bytes = new List<byte>();
        foreach (var part in parts)
        {
            bytes.AddRange(part switch
            {
                int i => BitConverter.GetBytes(i),
                byte[] b => b,
                string s => [.. Encoding.ASCII.GetBytes(s), 0],
                _ => throw new ArgumentException(),
            });
        }
        return [.. bytes];
    }

    private static uint Count(byte[] message, int index) => BinaryPrimitives.ReadUInt32LittleEndian(message.AsSpan(index * 4));

    [Fact]
    public void FactionsAreSetAndRaised()
    {
        var state = Uploaded();
        const int factions = 40 + 0x80 + 0x2198;
        state.Apply(0x187, Body(3, 1, 200));
        state.Apply(0x187, Body(3, 2, 5));
        state.Apply(0x185, Body(3, 0x30));
        state.Apply(0x186, Body(3, 0x10));
        var entry = state.Write1B1(new HuntLists()).AsSpan(factions + 3 * 24, 24);
        Assert.Equal(127, entry[2]);
        Assert.Equal(5f, BinaryPrimitives.ReadSingleLittleEndian(entry[0xC..]));
        Assert.Equal(0x20u, BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]));

        state.Apply(0x188, Body(3, 1, 10));
        Assert.Equal(127, state.Write1B1(new HuntLists())[factions + 3 * 24 + 2]);
        state.Apply(0x188, Body(4, 1, 20));
        Assert.Equal(20, state.Write1B1(new HuntLists())[factions + 4 * 24 + 2]);
    }

    [Fact]
    public void IndexedRecordsGrowTheirListAndNamedOnesGo()
    {
        var state = Uploaded();
        state.Apply(0x1C7, Body(2, new byte[36]));
        Assert.Equal(0x22u, Count(state.Write1B1(new HuntLists()), 3));

        var record = new byte[96];
        Encoding.ASCII.GetBytes("door", record);
        state.Apply(0x1BF, Body(-1, 7, record));
        state.Apply(0x1BF, Body(-1, 7, record));
        state.Apply(0x1BF, Body(5, 8, record));
        Assert.Equal(2u, Count(state.Write1B2(new RegionKills()), 5));
        state.Apply(0x1C0, Body(7, "door"));
        Assert.Equal(1u, Count(state.Write1B2(new RegionKills()), 5));

        var mouseOver = new byte[88];
        mouseOver[0] = 9;
        state.Apply(0x1D0, mouseOver);
        state.Apply(0x1D0, mouseOver);
        Assert.Equal(1u, Count(state.Write1B4(), 4));
        Assert.Equal(1u, Count(state.Write1B3(), 5));
    }

    [Fact]
    public void ACutShortUploadChangesNothing()
    {
        var state = new WorldState();
        Assert.False(state.Read(0x1B1, new byte[40], out _));
        Assert.False(state.Has(0x1B1));
    }
}
