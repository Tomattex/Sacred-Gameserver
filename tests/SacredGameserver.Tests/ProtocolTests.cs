using System.Net;
using System.Text;
using SacredGameserver.Protocol;
using SacredGameserver.Protocol.Game;
using SacredGameserver.Protocol.Lan;
using SacredGameserver.Protocol.Lobby;
using SacredGameserver.Protocol.TinCat;

namespace SacredGameserver.Tests;

// Expected values were computed independently from the disassembly of gameserver.exe / tincat2.dll.
public class ProtocolTests
{
    private static readonly byte[] Digits = Encoding.ASCII.GetBytes("123456789");

    [Fact]
    public void TinCatCrcIsUnseededCrc32()
    {
        Assert.Equal(0x2DFD2D88u, TinCatCrc.Compute(Digits));
        Assert.Equal(0u, TinCatCrc.Compute([]));
    }

    [Fact]
    public void MessageChecksumMatchesTheOriginal()
    {
        Assert.Equal(0x1063D27Du, MessageChecksum.Compute(Digits));
        Assert.Equal(0xB366C9A5u, MessageChecksum.Compute(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray()));
    }

    [Fact]
    public void SizeHeaderInterleavesNibbles()
    {
        var header = new byte[10];
        MessagePacking.WriteHeader(header, 0x12345, 0x6789ABC, 0xDEADBEEF);
        Assert.Equal(Convert.FromHexString("b5a49382716cefbeadde"), header);
        MessagePacking.ReadHeader(header, out var packed, out var plain, out var checksum);
        Assert.Equal(0x12345, packed);
        Assert.Equal(0x6789ABC, plain);
        Assert.Equal(0xDEADBEEFu, checksum);
    }

    [Fact]
    public void SmallBlocksAreXorChained()
    {
        var plain = Enumerable.Range(0, 10).Select(i => (byte)i).ToArray();
        var block = MessagePacking.Pack(plain);
        Assert.Equal(Convert.FromHexString("00000000000a12c082f2adc6d4b6548bad6b0809"), block);
        Assert.True(MessagePacking.TryUnpack(block, out var back, out _));
        Assert.Equal(plain, back);
    }

    [Fact]
    public void LargeBlocksAreCompressed()
    {
        var plain = Enumerable.Range(0, 5000).Select(i => (byte)(i % 7)).ToArray();
        var block = MessagePacking.Pack(plain);
        Assert.True(block.Length < plain.Length);
        Assert.True(MessagePacking.TryUnpack(block, out var back, out var error), error);
        Assert.Equal(plain, back);
    }

    [Fact]
    public void CorruptBlocksAreRejected()
    {
        var block = MessagePacking.Pack(new byte[200]);
        block[^1] ^= 0xFF;
        Assert.False(MessagePacking.TryUnpack(block, out _, out var error));
        Assert.Equal("checksum mismatch", error);
    }

    [Fact]
    public void ServerMessagesCarryOriginAndValidChecksum()
    {
        var bytes = GameMessage.Create(MessageType.Welcome, [1, 3, 0, 0, 0, 0]);
        var m = new GameMessage(bytes);
        Assert.Equal(22, m.Length);
        Assert.Equal(GameMessage.ServerOrigin, m.Origin);
        Assert.Equal(0, m.Sender);
        Assert.Equal(MessageType.Welcome, m.Type);
        Assert.True(m.ChecksumValid);

        GameMessage.StampSequence(bytes, 42);
        Assert.True(new GameMessage(bytes).ChecksumValid);
        Assert.Equal(42, new GameMessage(bytes).Sequence);
    }

    [Fact]
    public void BlocksSplitIntoMessages()
    {
        var a = GameMessage.Create(0x005, new byte[0x104], origin: 3);
        var b = GameMessage.Create(0x153, [1, 0, 0, 0], origin: 3);
        var messages = GameMessage.Split(a.Concat(b).ToArray()).ToList();
        Assert.Equal([0x005, 0x153], messages.Select(m => (int)m.Type));
        Assert.All(messages, m => Assert.True(m.ChecksumValid));
    }

    [Fact]
    public void VersionCheckOfSacredGold()
    {
        // game version 2.28 (2028), tincat build 28
        Assert.Equal(56504, ProtocolVersion.Check());
    }

    [Fact]
    public void LanAnnouncementRoundTrip()
    {
        var a = new LanAnnouncement(ProtocolVersion.Check(), 2006, IPAddress.Parse("192.168.1.20"),
            ServerFlags.Dedicated | ServerFlags.FreeGame, 3, 16, "Ancaria");
        var plain = a.ToPlain();
        Assert.Equal(LanAnnouncement.Size, plain.Length);
        Assert.Equal(0xC0A80114u, BitConverter.ToUInt32(plain, 4));

        Assert.True(LanAnnouncement.TryParse(a.ToDatagram(), out var zlib));
        Assert.Equal(a, zlib);
        Assert.True(LanAnnouncement.TryParse(MemoryPacking.PackXor(plain), out var xor));
        Assert.Equal(a, xor);
    }

    [Fact]
    public void TinCatHeaderRoundTrip()
    {
        var h = new TinCatHeader(TinCatHeader.ServerId, 7, TinCatMessageType.CustomData, 0, 12, 0x1234);
        var bytes = new byte[TinCatHeader.Size];
        h.Write(bytes);
        Assert.True(TinCatHeader.TryRead(bytes, out var back));
        Assert.Equal(h, back);
    }
}
