using System.Buffers.Binary;
using SacredGameserver.Game;
using Xunit.Abstractions;

namespace SacredGameserver.Tests;

public class SavegameTests(ITestOutputHelper output)
{
    /// <summary>A savegame with one packed and one plain chunk and an empty entry.</summary>
    private static byte[] SmallSavegame()
    {
        var header = new byte[0x100];
        "AMH"u8.CopyTo(header);
        header[3] = 0x1B;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), 3);
        var hero = Enumerable.Range(0, 300).Select(i => (byte)(i % 7)).ToArray();
        var packed = Savegame.Deflate(hero);
        var preview = Enumerable.Range(0, 556).Select(i => (byte)i).ToArray();
        using var file = new MemoryStream();
        file.Write(header);
        var table = new byte[36];
        var heroAt = 0x100 + 36;
        BinaryPrimitives.WriteInt32LittleEndian(table, Savegame.HeroSelf);
        BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(4), heroAt);
        BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(8), hero.Length);
        BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(12), Savegame.Preview);
        BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(16), heroAt + 32 + packed.Length);
        BinaryPrimitives.WriteInt32LittleEndian(table.AsSpan(20), 0x22C);
        file.Write(table);
        var zip = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(zip, 0xBAADC0DE);
        BinaryPrimitives.WriteInt32LittleEndian(zip.AsSpan(4), packed.Length);
        file.Write(zip);
        file.Write(packed);
        file.Write(preview);
        return file.ToArray();
    }

    [Fact]
    public void ChunksReadBackAfterWriting()
    {
        var save = Savegame.Parse(SmallSavegame())!;
        Assert.Equal(300, save[Savegame.HeroSelf]!.Length);
        save[Savegame.HeroSelf] = [1, 2, 3];
        var again = Savegame.Parse(save.ToArray())!;
        Assert.Equal([1, 2, 3], again[Savegame.HeroSelf]);
        Assert.Equal(556, again[Savegame.Preview]!.Length);
        Assert.Null(again[Savegame.HeroMap]);
        Assert.Null(Savegame.Parse("not a savegame"u8.ToArray()));
    }

    [Fact]
    public void ItemsCoverTheirCells()
    {
        var data = new byte[0x115C];
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(8), 20);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10), 8);
        var inventory = new Inventory(data);
        // Type 0xFA7 is 2 x 2.
        Assert.True(inventory.Place(21, 0x500, 0xFA7));
        Assert.False(inventory.Place(42, 0x501, 0xFA7));
        Assert.Equal([0x500], inventory.Items());
        var covered = inventory.Data.AsSpan(0x40C + 12 * 42, 12).ToArray();
        Assert.Equal(new byte[] { 0, 0, 0, 0, 1, 1, 1, 0, 0, 0, 0, 0 }, covered);
        Assert.Equal(0x10, inventory.Data[2] & 0x10);
        inventory.Remove(42);
        Assert.Empty(inventory.Items());
        Assert.True(inventory.Data.AsSpan(0x40C, 0xC00).IndexOfAnyExcept((byte)0) < 0);
        Assert.True(inventory.Place(42, 0x501, 0xFA7));
        inventory.AddScroll(7);
        inventory.AddQuestItem(3, 4);
        Assert.Equal(0x115C + 8 + 4, inventory.Data.Length);
    }

    /// <summary>A creature's or an item's network data: its markers and the given values.</summary>
    private static byte[] ObjectData(int size, uint magic, int reference, int type, params (int Offset, int Value)[] values)
    {
        var data = new byte[size];
        BinaryPrimitives.WriteUInt32LittleEndian(data, 0xFEEDF00D);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4), reference);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), type);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(41), 0xF00DFACE);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(121), magic);
        foreach (var (offset, value) in values)
        {
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(offset), value);
        }
        return data;
    }

    private static byte[] LobbyData(params (int Type, byte[] Data)[] chunks)
    {
        var file = new byte[0x100 + 12 * chunks.Length];
        "AMH"u8.CopyTo(file);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(4), chunks.Length);
        foreach (var (i, (type, data)) in chunks.Index())
        {
            var packed = Savegame.Deflate(data);
            byte[] chunk = type == Savegame.Preview
                ? data
                : [.. BitConverter.GetBytes(0xBAADC0DE), .. BitConverter.GetBytes(packed.Length), .. new byte[24], .. packed];
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x100 + 12 * i), type);
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x104 + 12 * i), file.Length);
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x108 + 12 * i), data.Length);
            file = [.. file, .. chunk];
        }
        var blob = Savegame.Deflate(file);
        return [.. new byte[556], .. BitConverter.GetBytes(blob.Length), .. BitConverter.GetBytes(file.Length), .. blob];
    }

    [Fact]
    public void TheMountIsSavedWithWhatItWears()
    {
        const int horse = 400, saddle = 401, sword = 402, bow = 403, slot = 2, slots = 125, sheet = 445;
        const uint creature = 0xC0DEF00D, item = 0xBAADC0DE;
        var marker = (sheet, unchecked((int)0xDEADBEEF));
        byte[] hero = [.. new byte[16], .. HeroRecord.CreatureToSave(
            ObjectData(533, creature, slot, 4, marker, (36, slot), (slots + 4 * 0xD, sword)))!];
        BinaryPrimitives.WriteInt32LittleEndian(hero.AsSpan(16 + 921), horse);
        (uint, byte[]) Item(int reference, int type) =>
            ((uint)type, ObjectData(265, item, reference, type, (36, slot), (261, unchecked((int)item))));
        var objects = new Dictionary<int, (uint, byte[])>
        {
            [horse] = (552, ObjectData(533, creature, horse, 552, marker, (36, slot), (slots + 4 * 5, saddle), (sheet + 52, 6), (523, slot))),
            [saddle] = Item(saddle, 3000),
            [sword] = Item(sword, 3001),
            [bow] = Item(bow, 3002),
        };
        var inventory = Inventory.Empty(slot).Data;
        BinaryPrimitives.WriteInt32LittleEndian(inventory.AsSpan(0x100C), sword);
        BinaryPrimitives.WriteInt32LittleEndian(inventory.AsSpan(0x100C + 12), bow);
        var character = CharacterSave.FromLobby(LobbyData(
            (Savegame.HeroSelf, hero),
            (Savegame.Inventory, inventory), (Savegame.Inventory2, Inventory.Empty(0x11).Data),
            (Savegame.HeroItems, new byte[4]), (Savegame.Preview, new byte[556])), slot)!;
        Assert.NotNull(character);

        character.ToLobbyData(r => objects.TryGetValue(r, out var o) ? o : null);

        // 16 of the hero's 19 slots, all empty, the horse and its only item, then the weapon sets' 10 places.
        var file = Savegame.Parse(character.SavedFile)!;
        var items = file[Savegame.HeroItems]!;
        Assert.Equal(28, BinaryPrimitives.ReadInt32LittleEndian(items));
        Assert.True(items.AsSpan(4, 4 * 16).IndexOfAnyExcept((byte)0) < 0);
        var saved = items.AsSpan(4 + 4 * 16);
        Assert.Equal(552, BinaryPrimitives.ReadInt32LittleEndian(saved));
        Assert.Equal(0xFEEDF00D, BinaryPrimitives.ReadUInt32LittleEndian(saved[4..]));
        // An object's type, reference, wearer and owner. The hero is always object 1 there, whatever its slot was.
        (int Type, int Reference, int Wearer, int Owner) Head(ReadOnlySpan<byte> o) => (BinaryPrimitives.ReadInt32LittleEndian(o),
            BinaryPrimitives.ReadInt32LittleEndian(o[14..]), BinaryPrimitives.ReadInt32LittleEndian(o[41..]), o[54]);
        const int itemSize = 4 + 394;
        Assert.Equal((552, horse, 0, 1), Head(saved));
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(saved[(4 + 921)..]));
        Assert.Equal((3000, saddle, horse, 1), Head(saved[(4 + 1225)..]));
        Assert.Equal((3001, sword, 1, 1), Head(saved[(4 + 1225 + itemSize)..]));
        Assert.Equal((3002, bow, 0, 1), Head(saved[(4 + 1225 + 2 * itemSize)..]));
        Assert.Equal((0, 1, 0, 1), Head([0, 0, 0, 0, .. file[Savegame.HeroSelf]!.AsSpan(16)]) with { Type = 0 });
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(file[Savegame.Inventory]!));
        // Its type, base attributes (creature +0x3F2) and level.
        var block = saved.Slice(4 + 945 + 4 + 24, 0xEE);
        Assert.Equal(552, BinaryPrimitives.ReadInt32LittleEndian(block));
        Assert.Equal(new byte[] { 12, 0, 11, 0, 18, 0, 12, 0, 0, 0, 6, 0, 6, 0 }, block.Slice(0x42, 14).ToArray());
        Assert.All(new uint[] { 201, 261, 550, 551, 552, 553, 554, 555, 556, 557, 558 },
            t => Assert.True(ObjectTypes.IsHorse(t) && ObjectTypes.HorseAttributes(t)!.Length == 6));
    }

    /// <summary>Every item of a saved grid (SACREDGS_SAVE) taken out through a covered cell and put back.</summary>
    [SkippableFact]
    public void SavedGridsComeBackWhenTheirItemsMove()
    {
        var pax = Environment.GetEnvironmentVariable("SACREDGS_SAVE");
        Skip.If(pax is null, "SACREDGS_SAVE not set");
        var save = Savegame.Parse(File.ReadAllBytes(pax!))!;
        foreach (var type in new[] { Savegame.Inventory, Savegame.Inventory2 })
        {
            var original = save[type]!;
            var inventory = new Inventory((byte[])original.Clone());
            var width = BinaryPrimitives.ReadUInt16LittleEndian(original.AsSpan(8));
            var placed = new List<(int Position, int Ref, uint Type)>();
            for (var cell = 0; cell < 256; cell++)
            {
                var c = original.AsSpan(0x40C + 12 * cell, 12);
                if (BinaryPrimitives.ReadInt32LittleEndian(c) is var reference and not 0)
                {
                    placed.Add((cell, reference, BinaryPrimitives.ReadUInt32LittleEndian(c[8..])));
                    Assert.Equal((c[5], c[6]), ((byte, byte))ItemSizes.Of(BinaryPrimitives.ReadUInt32LittleEndian(c[8..])));
                    inventory.Remove(cell + (c[5] - 1) + (c[6] - 1) * width);
                }
            }
            foreach (var (position, reference, itemType) in placed)
            {
                Assert.True(inventory.Place(position, reference, itemType));
            }
            inventory.SetFlags(BinaryPrimitives.ReadUInt16LittleEndian(original.AsSpan(2)));
            Assert.Equal(original, inventory.Data);
            output.WriteLine($"0x{type:X2}: {placed.Count} items moved and back");
        }
    }

    /// <summary>
    /// Builds the savegame of a recorded session's hero (SACREDGS_REPLAY, connection 1) from the client's own save
    /// of it (SACREDGS_SAVE) taken as the one the lobby sent, and compares the two: what the network carries must
    /// come out as the client saved it.
    /// </summary>
    [SkippableFact]
    public void RecordedSessionSavesLikeTheClient()
    {
        var pax = Environment.GetEnvironmentVariable("SACREDGS_SAVE");
        var capture = Environment.GetEnvironmentVariable("SACREDGS_REPLAY");
        Skip.If(pax is null || capture is null, "SACREDGS_SAVE / SACREDGS_REPLAY not set");
        var file = File.ReadAllBytes(pax!);
        var client = Savegame.Parse(file)!;
        var packed = Savegame.Deflate(file);
        var lobby = new byte[556 + 8 + packed.Length];
        client[Savegame.Preview]!.CopyTo(lobby, 0);
        BinaryPrimitives.WriteInt32LittleEndian(lobby.AsSpan(556), packed.Length);
        BinaryPrimitives.WriteInt32LittleEndian(lobby.AsSpan(560), file.Length);
        packed.CopyTo(lobby, 564);

        var character = CharacterSave.FromLobby(lobby, 1)!;
        Assert.NotNull(character);
        var world = new WorldCache();
        foreach (var m in Replay.Load(capture!, connection: 1))
        {
            character.Observe(m.Type, m.Body, world.TypeOf);
            if (WorldCache.IsCreate(m.Type) || WorldCache.IsUpdate(m.Type) || WorldCache.IsDestroy(m.Type))
            {
                world.Record(1, m.Type, m.Body);
            }
        }
        var data = character.ToLobbyData(world.LatestData);
        var saved = Savegame.Parse(Savegame.Inflate(data.AsSpan(564, BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(556)))))!;
        Assert.Equal(saved[Savegame.Preview], data[..556]);
        foreach (var type in new[] { 0xC7, 0xCA, 0xCB, 0xC8, 0xC3, 0xC4, 0xCD, 0xCE })
        {
            var a = saved[type]!;
            var b = client[type]!;
            Assert.Equal(b.Length, a.Length);
            output.WriteLine($"0x{type:X2}: {a.Zip(b).Count(p => p.First != p.Second)} of {a.Length} bytes differ from the client's save");
        }
        // Kept, or taken from the player record: as the client saved them.
        Assert.Equal(client[Savegame.HeroData3], saved[Savegame.HeroData3]);
        Assert.Equal(client[Savegame.HeroMap], saved[Savegame.HeroMap]);
        Assert.Equal(client[Savegame.HeroStats], saved[Savegame.HeroStats]);
        // The preview differs in the "Closed Net" flag only.
        Assert.Equal(1, saved[Savegame.Preview]!.Zip(client[Savegame.Preview]!).Count(p => p.First != p.Second));
    }
}
