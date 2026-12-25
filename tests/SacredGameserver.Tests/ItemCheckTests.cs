using System.Buffers.Binary;
using SacredGameserver.Configuration;
using SacredGameserver.Game;
using SacredGameserver.Protocol.Game;

namespace SacredGameserver.Tests;

/// <summary>
/// The item check with made up game files. That it agrees with the original was checked with every type of the real
/// ones and some 700 items of real heroes, as they were and altered.
/// </summary>
public class ItemCheckTests
{
    private const int Sword = 1712;
    private const int Relic = 1713;
    private const int Gem = 1714;

    /// <summary>Weapon.pak, Items.pak, Items03.pak, wpmod.bin and Balance.bin with three types.</summary>
    private static byte[][] GameFiles()
    {
        var weapons = new byte[256 + 4 * 258];
        BinaryPrimitives.WriteInt32LittleEndian(weapons.AsSpan(4), 4);
        var items = new byte[0x60100 + 0x80 * 2000];
        void Add(int index, int type, uint flags, byte kind, Action<Span<byte>> fill)
        {
            var record = weapons.AsSpan(256 + 258 * index, 258);
            record[0x23] = 1;
            var template = record[0x80..];
            BinaryPrimitives.WriteInt32LittleEndian(template, type);
            BinaryPrimitives.WriteUInt32LittleEndian(template[4..], flags);
            fill(template);
            items[0x60100 + 0x80 * type + 0x2E] = kind;
        }
        Add(0, 925, 0, 1, _ => { });
        Add(1, Sword, 0, 5, t => { Short(t, 0x1C, 10); Short(t, 0x24, 20); Short(t, 0x2C, 4); });
        Add(2, Relic, 0xF0000, 5, t => { Short(t, 0x1C, 10); Short(t, 0x24, 20); Short(t, 0x3A, 1); Int(t, 0x4A, 7); Short(t, 0x6A, 5); });
        Add(3, Gem, 0, 8, t => { Short(t, 0x32, 6); Int(t, 0x4A, 7); Short(t, 0x6A, 2); });

        // One kind of item for all three: 50 points, attack up to 25 percent, a first bonus of code 7 up to 10.
        var modifiers = new byte[4 + 0xD4 + 4 + 24];
        Int(modifiers, 0, 1);
        Int(modifiers, 4, Sword);
        Int(modifiers, 8, Relic);
        Int(modifiers, 12, Gem);
        Int(modifiers, 4 + 0x14, 3);
        Int(modifiers, 4 + 0x18, 50);
        Int(modifiers, 4 + 0x88, 25);
        Int(modifiers, 4 + 0xD4, 1);
        var bonus = modifiers.AsSpan(4 + 0xD4 + 4);
        Short(bonus, 0, 100);
        Int(bonus, 4, 7);
        Short(bonus, 8, 1);
        Short(bonus, 10, 10);
        Int(bonus, 16, 20);

        var balance = new byte[0x1200];
        void Float(int at, float value) => BinaryPrimitives.WriteSingleLittleEndian(balance.AsSpan(at), value);
        // The level brackets, then an item's strength at level 0 and 100.
        for (var i = 0; i < 5; i++)
        {
            Int(balance, 0x9B8 + 4 * i, 20 + 40 * i);
        }
        Float(0x200, 25);
        Float(0x204, 275);
        Float(0x1120, 0.8f);
        Float(0x9D4, 0.6f);
        Float(0x9D8, 1);
        Float(0x9DC, 1);
        // Codes below 200: 0.08 a level.
        Float(0x1070 + 8, 0.08f);
        Float(0x1070 + 16, 0.017f);
        Float(0x1070 + 20, 3);
        return [weapons, items, [], modifiers, balance];
    }

    private static void Short(Span<byte> r, int at, int value) => BinaryPrimitives.WriteInt16LittleEndian(r[at..], (short)value);
    private static void Int(Span<byte> r, int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(r[at..], value);
    private static short Short(ReadOnlySpan<byte> r, int at) => BinaryPrimitives.ReadInt16LittleEndian(r[at..]);

    private static ItemData Data()
    {
        var files = GameFiles();
        return new ItemData(files[0], files[1], files[2], files[3], files[4]);
    }

    private static byte[] Made(ItemData data, int type) => [.. data.TemplateOf(type).Record];

    [Fact]
    public void TemplatesGetTheirLevelFromTheirDamage()
    {
        // 15 damage of 50 points are 30 percent: 5 over the start, 2 of the 250 a hundred levels are.
        Assert.Equal(2, Made(Data(), Sword)[0x19]);
        Assert.Equal(1, Made(Data(), Sword)[0x14]);
    }

    [Fact]
    public void ItemsAsTheyAreMadePass()
    {
        var data = Data();
        var check = new ItemCheck(data);
        foreach (var type in new[] { Sword, Relic, Gem })
        {
            var item = Made(data, type);
            Assert.False(check.Check(item, [], repair: true).Changed);
        }
        var upgraded = Made(data, Sword);
        upgraded[0xC] = 0;
        Assert.False(check.Check(upgraded, Made(data, Gem), repair: false).Cheated);
    }

    [Fact]
    public void WhatIsTooHighIsCutDown()
    {
        var data = Data();
        var check = new ItemCheck(data);
        var item = Made(data, Sword);
        Int(item, 0x4A, 7);
        Short(item, 0x6A, 1);
        Short(item, 0x2C, 400);
        var given = item.ToArray();
        Assert.Equal(new ItemCheck.Result(true, 0), check.Check(item, [], repair: false));
        Assert.Equal(given, item);
        check.Check(item, [], repair: true);
        Assert.InRange(Short(item, 0x2C), 1, 20);

        // Without a first bonus its type can have it gets one; a too high one is cut down.
        item = Made(data, Sword);
        Short(item, 0x2C, 400);
        check.Check(item, [], repair: true);
        Assert.Equal(7, item[0x4A]);
        item = Made(data, Sword);
        Int(item, 0x4A, 7);
        Short(item, 0x6A, 500);
        Assert.True(check.Check(item, [], repair: true).Changed);
        Assert.InRange(Short(item, 0x6A), 1, 20);

        // A unique item has its own values, whoever has it.
        item = Made(data, Relic);
        Int(item, 0x4A, 9);
        Short(item, 0x6A, 5000);
        Assert.True(check.Check(item, [], repair: true).Changed);
        Assert.Equal((7, 5), (item[0x4A], Short(item, 0x6A)));
    }

    [Fact]
    public void UnknownTypesAndForeignUpgradesAreCheats()
    {
        var data = Data();
        var check = new ItemCheck(data);
        var item = Made(data, Sword);
        Int(item, 0, 1999);
        Assert.True(check.Check(item, [], repair: false).Cheated);

        // A sword can't be an upgrade of another.
        Assert.True(check.Check(Made(data, Relic), Made(data, Sword), repair: false).Impossible > 0);
    }

    [Fact]
    public async Task ACorrectedItemGoesToThePlayersThatHaveIt()
    {
        var directory = Directory.CreateTempSubdirectory("sacredgs-items-").FullName;
        try
        {
            var files = GameFiles();
            foreach (var (name, content) in new[] { "Pak/Weapon.pak", "Pak/Items.pak", "Pak/Items03.pak", "Bin/wpmod.bin", "Bin/Balance.bin" }.Zip(files))
            {
                Directory.CreateDirectory(Path.Combine(directory, Path.GetDirectoryName(name)!));
                await File.WriteAllBytesAsync(Path.Combine(directory, name), content);
            }
            await using var server = await TestServer.StartAsync(new ServerOptions { GameDirectory = directory, ItemCheck = ItemCheckMode.Repair });
            await using var host = await RoutingTests.EnterAsync(server, 1, 100);
            await using var joiner = await RoutingTests.EnterAsync(server, 2, 100);
            var record = Made(Data(), Sword);
            Short(record, 0x2C, 400);
            foreach (var (reference, own) in new[] { (0x40, record), (0x41, new byte[ItemData.RecordSize]) })
            {
                var item = WorldCacheTests.Item(reference, Sword, 0, owner: 1, holder: 0);
                own.CopyTo(item, 8 + 127);
                await host.SendAsync(GameMessage.Create(WorldCache.Create, item, 1, 1));
                await joiner.ReceiveUntilAsync(WorldCache.Create);
            }
            foreach (var reference in new[] { 0x40, 0x41 })
            {
                await host.SendAsync(GameMessage.Create(0x13F, [.. BitConverter.GetBytes(reference), .. BitConverter.GetBytes(reference - 0x40), 1, 0, 0, 0], 1, 1));
            }

            // Both get the first one corrected, its owner too; the second can't exist and is just gone.
            foreach (var client in new[] { host, joiner })
            {
                var corrected = (await client.ReceiveUntilAsync(0x16A)).Last();
                Assert.Equal(0, corrected.Origin);
                Assert.Equal(0x40, BinaryPrimitives.ReadInt32LittleEndian(corrected.Body));
                Assert.InRange(Short(corrected.Body, 24 + 127 + 0x2C), 1, 20);
            }
            await host.SendAsync(GameMessage.Create(0x19C, [.. BitConverter.GetBytes(0x41), 2, 0, 0, 0], 1, 1));
            Assert.DoesNotContain(await joiner.ReceiveForAsync(TimeSpan.FromMilliseconds(300)), m => WorldCache.IsUpdate(m.Type));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
