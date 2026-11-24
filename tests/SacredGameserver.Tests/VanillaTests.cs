using System.Buffers.Binary;
using System.Net;
using SacredGameserver.Protocol.Game;
using Xunit.Abstractions;

namespace SacredGameserver.Tests;

/// <summary>
/// Talks to a running original gameserver.exe to check this implementation against it. Skipped unless
/// SACREDGS_VANILLA (its ip:port) and SACREDGS_VANILLA_DIR (its folder, for the data checksums) are set.
/// </summary>
public class VanillaTests(ITestOutputHelper output)
{
    private static readonly string? Target = Environment.GetEnvironmentVariable("SACREDGS_VANILLA");
    private static readonly string? Folder = Environment.GetEnvironmentVariable("SACREDGS_VANILLA_DIR");

    public static bool Disabled => Target is null || Folder is null;

    [SkippableFact]
    public async Task OriginalAnswersOurFirstContact()
    {
        Skip.If(Disabled, "SACREDGS_VANILLA / SACREDGS_VANILLA_DIR not set");
        var endPoint = IPEndPoint.Parse(Target!);

        var body = FakeClient.FirstContactBody("Differential");
        foreach (var file in FirstContact.DataFiles)
        {
            var path = file.Path is null ? null : Path.Combine(Folder!, file.Path.Replace('\\', Path.DirectorySeparatorChar));
            var content = path is not null && File.Exists(path) ? File.ReadAllBytes(path) : null;
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(file.Offset), FirstContact.ChecksumOf(file, content) ?? 0);
        }

        await using var client = await FakeClient.ConnectAsync(endPoint.Port);
        await client.SendAsync(GameMessage.Create(MessageType.FirstContact, body));
        var messages = await client.ReceiveForAsync(TimeSpan.FromSeconds(3));
        foreach (var m in messages)
        {
            var preview = Convert.ToHexString(m.Body[..Math.Min(m.Body.Length, 600)]);
            output.WriteLine($"{MessageType.Name(m.Type),-16} origin {m.Origin,2} seq {m.Sequence,3} {m.Body.Length,6}b {preview}");
        }
        Assert.Contains(messages, m => m.Type == MessageType.Welcome);
        var list = messages.Single(m => m.Type == MessageType.PlayerList);
        output.WriteLine("record 0: " + Convert.ToHexString(list.Body[..0x40]));
        output.WriteLine("record 1: " + Convert.ToHexString(list.Body.Slice(834, 0x40)));
        output.WriteLine("record 1 hero: " + Convert.ToHexString(list.Body.Slice(834 + 0x116, 0x20)));
    }
}
