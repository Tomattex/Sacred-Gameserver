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

    private static byte[] FirstContactFor(string name)
    {
        var body = FakeClient.FirstContactBody(name);
        foreach (var file in FirstContact.DataFiles)
        {
            var path = file.Path is null ? null : Path.Combine(Folder!, file.Path.Replace('\\', Path.DirectorySeparatorChar));
            var content = path is not null && File.Exists(path) ? File.ReadAllBytes(path) : null;
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(file.Offset), FirstContact.ChecksumOf(file, content) ?? 0);
        }
        return body;
    }

    /// <summary>
    /// Plays <see cref="Scenario"/> against the original and against this server and requires the same transcript,
    /// leaving out the messages whose content depends on time or addresses.
    /// </summary>
    [SkippableFact]
    public async Task ScenarioTranscriptsMatch()
    {
        Skip.If(Disabled, "SACREDGS_VANILLA / SACREDGS_VANILLA_DIR not set");
        var original = await Scenario.RunAsync(IPEndPoint.Parse(Target!), FirstContactFor);
        await using var ours = await TestServer.StartAsync(new Configuration.ServerOptions());
        var mine = await Scenario.RunAsync(new IPEndPoint(IPAddress.Loopback, ours.Port), FirstContactFor);
        output.WriteLine("---- original");
        original.ForEach(output.WriteLine);
        output.WriteLine("---- this server");
        mine.ForEach(output.WriteLine);

        static List<string> Comparable(List<string> lines) => lines
            .Where(l => !l.Contains("PLAYER_LIST") && !l.Contains("CALENDAR") && !l.Contains("TIMESYNC"))
            .ToList();
        Assert.Equal(Comparable(original), Comparable(mine));
    }

    /// <summary>
    /// Replays what a real client sent in a --capture recording (SACREDGS_REPLAY, connection 1) to the original and
    /// prints what each server answers, as JSON lines next to the recording.
    /// </summary>
    [SkippableFact]
    public async Task ReplayCapture()
    {
        var capture = Environment.GetEnvironmentVariable("SACREDGS_REPLAY");
        Skip.If(Disabled || capture is null, "SACREDGS_VANILLA / SACREDGS_VANILLA_DIR / SACREDGS_REPLAY not set");
        var sent = Replay.Load(capture!, connection: 1);
        // The data checksums must match the original's folder, not the recording player's install.
        var first = sent[0].Body;
        var reference = FirstContactFor("Replay");
        foreach (var file in FirstContact.DataFiles)
        {
            reference.AsSpan(file.Offset, 4).CopyTo(first.AsSpan(file.Offset));
        }

        var original = await Replay.RunAsync(IPEndPoint.Parse(Target!), sent);
        await File.WriteAllLinesAsync(capture + ".original", original);
        await using var ours = await TestServer.StartAsync(new Configuration.ServerOptions());
        var mine = await Replay.RunAsync(new IPEndPoint(IPAddress.Loopback, ours.Port), sent);
        await File.WriteAllLinesAsync(capture + ".ours", mine);
        output.WriteLine($"original: {original.Count} lines, this server: {mine.Count} lines");
    }

    /// <summary>
    /// Plays the recording (SACREDGS_REPLAY) until the hero is in the world, then a second player joins and asks
    /// for the world; both servers' answers go next to the recording (.joiner.original, .joiner.ours).
    /// </summary>
    [SkippableFact]
    public async Task ReplayCaptureWithJoiner()
    {
        var capture = Environment.GetEnvironmentVariable("SACREDGS_REPLAY");
        Skip.If(Disabled || capture is null, "SACREDGS_VANILLA / SACREDGS_VANILLA_DIR / SACREDGS_REPLAY not set");
        var sent = Replay.Load(capture!, connection: 1);
        var reference = FirstContactFor("Replay");
        foreach (var file in FirstContact.DataFiles)
        {
            reference.AsSpan(file.Offset, 4).CopyTo(sent[0].Body.AsSpan(file.Offset));
        }

        var original = await Replay.RunWithJoinerAsync(IPEndPoint.Parse(Target!), sent, FirstContactFor("Joiner"));
        await File.WriteAllLinesAsync(capture + ".joiner.original", original);
        await using var ours = await TestServer.StartAsync(new Configuration.ServerOptions());
        var mine = await Replay.RunWithJoinerAsync(new IPEndPoint(IPAddress.Loopback, ours.Port), sent, FirstContactFor("Joiner"));
        await File.WriteAllLinesAsync(capture + ".joiner.ours", mine);
    }

    [SkippableFact]
    public async Task OriginalAnswersOurFirstContact()
    {
        Skip.If(Disabled, "SACREDGS_VANILLA / SACREDGS_VANILLA_DIR not set");
        var endPoint = IPEndPoint.Parse(Target!);
        var body = FirstContactFor("Differential");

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
