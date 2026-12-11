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
    public void TriggersFollowTheOriginalsStateMachine()
    {
        var state = Uploaded();
        // A plain trigger takes and loses bits; one that fires locks until it is unlocked.
        state.Apply(0x1AE, Body(3, 0, 2, "plain"));
        state.Apply(0x1B0, Body(3, 5));
        Assert.Equal((3u, (ushort)7), state.Trigger(3));
        state.Apply(0x1AF, Body(3, 4));
        Assert.Equal((ushort)3, state.Trigger(3)!.Value.State);

        state.Apply(0x1AE, Body(5, 0x44, 0, "fires"));
        state.Apply(0x1B0, Body(5, 1));
        Assert.Equal((ushort)0x4001, state.Trigger(5)!.Value.State);
        state.Apply(0x1B0, Body(5, 2));
        state.Apply(0x1AF, Body(5, 1));
        Assert.Equal((ushort)0x4001, state.Trigger(5)!.Value.State);
        state.Apply(0x1AF, Body(5, 0x4000));
        state.Apply(0x1AF, Body(5, 1));
        Assert.Equal((ushort)0x4000, state.Trigger(5)!.Value.State);

        // Grown with empty entries, which no message can address; id 0 appends.
        Assert.Equal((0u, (ushort)0), state.Trigger(4));
        state.Apply(0x1B0, Body(4, 1));
        Assert.Equal((0u, (ushort)0), state.Trigger(4));
        state.Apply(0x1AE, Body(0, 0, 0, "next"));
        Assert.Equal((6u, (ushort)0), state.Trigger(6));

        // Using an object switches its trigger; a held one is released first.
        state.Apply(0x1B0, Body(6, 0x8001));
        Assert.Equal((ushort)0x8000, state.Trigger(6)!.Value.State);
        state.UseTrigger(6);
        Assert.Equal((ushort)1, state.Trigger(6)!.Value.State);
        state.UseTrigger(6);
        Assert.Equal((ushort)0, state.Trigger(6)!.Value.State);
        state.UseTrigger(0);
        Assert.Null(state.Trigger(7));
    }

    [Fact]
    public void QuestManagerMessagesChangeTheirLists()
    {
        var state = Uploaded();
        // Pools {id, 64 bytes, 5 u32, list, list, list, list} and quests {8 bytes with the pool at +1, 16 bytes, list
        // of 44-byte entries, list}.
        byte[] pool = Body(7, new byte[64], new byte[20], 3, 10, 20, 30, 0, 0, 0);
        byte[] quest = Body(new byte[] { 9, 0, 0, 0, 0, 0, 0, 0 }, new byte[16], 0, 1, 5);
        state.Apply(0x1BB, Body(0, pool));
        state.Apply(0x1BC, Body(0, quest));
        var todo = new byte[0x70];
        BinaryPrimitives.WriteInt32LittleEndian(todo.AsSpan(4), 2);
        BinaryPrimitives.WriteInt32LittleEndian(todo.AsSpan(0x68), 1);
        state.Apply(0x1B8, todo);
        var answer = state.Write1B4();
        // The pool's entry 2 got 0x1000000; the quest's last list got 2; quests grew by 0x20 empty ones.
        Assert.Equal(0x100001Eu, BinaryPrimitives.ReadUInt32LittleEndian(answer.AsSpan(40 + 88 + 12)));
        Assert.Equal(0x20u, Count(answer, 5));
        var questAt = 40 + 104 + 12;
        Assert.Equal([2, 5, 2], new[] { 28, 32, 36 }.Select(o => BinaryPrimitives.ReadInt32LittleEndian(answer.AsSpan(questAt + o))));

        state.Apply(0x1BE, Body(1, quest.Length, quest, 100, 200));
        answer = state.Write1B4();
        Assert.Equal(2u + 0x20, BinaryPrimitives.ReadUInt32LittleEndian(answer.AsSpan(40 + 88)));
        Assert.Equal(100u, BinaryPrimitives.ReadUInt32LittleEndian(answer.AsSpan(40 + 92)));

        // 0x1C5: two new keys share one growing list; removing drops entries starting with 12 zero bytes.
        var entry = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        state.Apply(0x1C5, Body(1, 77, 78, entry));
        state.Apply(0x1C5, Body(1, 77, 77, new byte[32]));
        Assert.Equal(2u, Count(state.Write1B1(new HuntLists()), 5));
        const int mapAt = 40 + 0x80 + 0x2198 + 0x1800;
        var written = state.Write1B1(new HuntLists());
        Assert.Equal([77, 2, 78, 2], new[] { 0, 4, 72, 76 }.Select(o => BinaryPrimitives.ReadInt32LittleEndian(written.AsSpan(mapAt + o))));
        state.Apply(0x1C5, Body(0, 77, 77, entry));
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(state.Write1B1(new HuntLists()).AsSpan(mapAt + 4)));

        // 0x1D1: names in case-blind order, a known one's list grows.
        state.Apply(0x1D1, Body(5, "beta"));
        state.Apply(0x1D1, Body(6, "Alpha"));
        state.Apply(0x1D1, Body(7, "ALPHA"));
        var named = state.Write1B2(new RegionKills());
        Assert.Equal(2u, Count(named, 0));
        Assert.Equal("Alpha", Encoding.ASCII.GetString(named, 40, 5));
        Assert.Equal([2, 6, 7], new[] { 0x80, 0x84, 0x88 }.Select(o => BinaryPrimitives.ReadInt32LittleEndian(named.AsSpan(40 + o))));
    }

    [Fact]
    public void CreatesRegisterNameHashesAndGroupsChange()
    {
        var state = Uploaded();
        // {ref, type, data: 0xFEEDF00D, ref, type, ..., hash at +37, 0xF00DFACE at +41, ...}.
        byte[] Create(int reference, int type, uint hash)
        {
            var body = new byte[8 + 0x80];
            BinaryPrimitives.WriteInt32LittleEndian(body, reference);
            BinaryPrimitives.WriteInt32LittleEndian(body.AsSpan(4), type);
            var data = body.AsSpan(8);
            BinaryPrimitives.WriteUInt32LittleEndian(data, 0xFEEDF00D);
            BinaryPrimitives.WriteInt32LittleEndian(data[4..], reference);
            BinaryPrimitives.WriteInt32LittleEndian(data[8..], type);
            BinaryPrimitives.WriteUInt32LittleEndian(data[37..], hash);
            BinaryPrimitives.WriteUInt32LittleEndian(data[41..], 0xF00DFACE);
            return body;
        }
        state.RegisterCreate(0x16E, Create(20, 1500, 0xAB));
        state.RegisterCreate(0x16E, Create(21, 1500, 1500));
        state.RegisterCreate(0x16E, Create(22, 800, 0xCD));
        state.RegisterCreate(0x16E, Create(23, 1500, 0x12));
        state.RegisterCreate(0x16E, Create(24, 1500, 0x12));
        var answer = state.Write1B3();
        Assert.Equal(2u, Count(answer, 6));
        Assert.Equal([0x12, 24, 0xAB, 20], new[] { 0, 4, 8, 12 }.Select(o => BinaryPrimitives.ReadInt32LittleEndian(answer.AsSpan(40 + o))));

        state.Apply(0x18F, Body(0, 0, 0, 7, 100));
        state.Apply(0x18F, Body(0, 0, 0, 7, 101));
        state.Apply(0x18F, Body(0, 0, 0, 7, 100));
        state.Apply(0x18F, Body(0, 0, 1, 7, 100));
        state.Apply(0x18F, Body(0, 1, 0, 7, 102));
        state.Apply(0x18F, Body(0, 0, 1, 8, 100));
        answer = state.Write1B3();
        Assert.Equal(1u, Count(answer, 0));
        Assert.Equal([7, 1, 101], new[] { 0, 4, 8 }.Select(o => BinaryPrimitives.ReadInt32LittleEndian(answer.AsSpan(40 + o))));
    }

    [Fact]
    public void RemovedObjectsLeaveTheState()
    {
        var state = Uploaded();
        // A creature: data with the cObject3D header at +41, sector 0x959, quest 0 at +101, the creature header at +121
        // and group 0x28 at +225.
        var data = new byte[240];
        BinaryPrimitives.WriteUInt32LittleEndian(data, 0xFEEDF00D);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), 30);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), 288);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(16), 0x959);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(37), 0xAB);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(41), 0xF00DFACE);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(101), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(121), 0xC0DEF00D);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(225), 0x28);
        state.RegisterCreate(0x16E, [.. BitConverter.GetBytes(30), .. BitConverter.GetBytes(288), .. data]);
        state.Apply(0x18F, Body(0, 0, 0, unchecked((int)0xFFFF0959), 30));
        state.Apply(0x18F, Body(0, 0, 0, 0x28, 31));
        state.Apply(0x18F, Body(0, 0, 0, 0x28, 30));
        byte[] Entry(int reference) => [.. BitConverter.GetBytes(reference), .. new byte[40]];
        state.Apply(0x1BC, Body(0, new byte[24], 3, Entry(30), Entry(32), Entry(30), 0));
        foreach (var (reference, text) in new[] { (30, "plain"), (30, "Use:x"), (30, "wegw"), (30, "See:y"), (33, "z") })
        {
            var death = new byte[68];
            BinaryPrimitives.WriteInt32LittleEndian(death, reference);
            Encoding.ASCII.GetBytes(text).CopyTo(death, 4);
            state.Apply(0x1C2, death);
        }

        state.Remove(30, 288, 288, data);
        var answer = state.Write1B3();
        Assert.Equal(0u, Count(answer, 6));
        // The sector's list is empty, group 0x28 keeps 31.
        Assert.Equal([0x28, 1, 31], new[] { 0, 4, 8 }.Select(o => BinaryPrimitives.ReadInt32LittleEndian(answer.AsSpan(40 + o))));
        Assert.Equal([unchecked((int)0xFFFF0959), 0], new[] { 12, 16 }.Select(o => BinaryPrimitives.ReadInt32LittleEndian(answer.AsSpan(40 + o))));
        // The quest's first entry for 30 went, the last taking its place.
        var quests = state.Write1B4();
        const int questAt = 40;
        Assert.Equal([2, 30, 32], new[] { 24, 28, 72 }.Select(o => BinaryPrimitives.ReadInt32LittleEndian(quests.AsSpan(questAt + o))));
        // The creature's death records went but "Use:" and "wegw".
        var deaths = state.Write1B2(new RegionKills());
        Assert.Equal(3u, Count(deaths, 3));

        state.Apply(0x1C1, Body(30));
        Assert.Equal(3u, Count(state.Write1B2(new RegionKills()), 3));
    }

    [Fact]
    public void ACutShortUploadChangesNothing()
    {
        var state = new WorldState();
        Assert.False(state.Read(0x1B1, new byte[40], out _));
        Assert.False(state.Has(0x1B1));
    }
}
