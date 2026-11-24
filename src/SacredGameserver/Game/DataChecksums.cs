using SacredGameserver.Configuration;
using SacredGameserver.Logging;
using SacredGameserver.Protocol.Game;

namespace SacredGameserver.Game;

/// <summary>
/// The reference the data-file checksums of joining players are compared with. The original computes it from its
/// own game files (0x493EA0); without a game folder the first player's files become the reference, which keeps
/// every player of a session on the same data without the server needing the game installed.
/// </summary>
public sealed class DataChecksums
{
    private readonly DataCheckMode _mode;
    private readonly Dictionary<DataFile, uint> _reference = [];

    private DataChecksums(DataCheckMode mode)
    {
        _mode = mode;
    }

    public static DataChecksums Create(ServerOptions options)
    {
        var checksums = new DataChecksums(options.DataCheck);
        if (options.DataCheck == DataCheckMode.GameFiles)
        {
            checksums.LoadFiles(options.GameDirectory!);
        }
        return checksums;
    }

    private void LoadFiles(string gameDirectory)
    {
        foreach (var file in FirstContact.DataFiles)
        {
            if (file.Path is null)
            {
                continue;
            }
            var path = Path.Combine(gameDirectory, file.Path.Replace('\\', Path.DirectorySeparatorChar));
            path = ResolveCase(path) ?? path;
            if (!File.Exists(path))
            {
                if (!file.Optional)
                {
                    throw new FileNotFoundException($"game file {file.Path} not found in {gameDirectory}", path);
                }
                _reference[file] = 0xFFFFFFFF;
                continue;
            }
            _reference[file] = MessageChecksum.Compute(File.ReadAllBytes(path));
        }
        Log.Info($"Data checksums computed from {gameDirectory}");
    }

    /// <summary>Returns the mismatch mask (0 if the player's files are acceptable).</summary>
    public uint Check(FirstContact contact)
    {
        if (_mode == DataCheckMode.Off)
        {
            return 0;
        }
        uint mismatch = 0;
        foreach (var file in FirstContact.DataFiles)
        {
            var reported = contact.Checksum(file);
            if (_reference.TryGetValue(file, out var expected))
            {
                if (reported != expected)
                {
                    mismatch |= file.MismatchBit;
                }
            }
        }
        return mismatch;
    }

    /// <summary>Takes the files of an accepted player as the reference where there is none yet.</summary>
    public void Learn(FirstContact contact)
    {
        if (_mode == DataCheckMode.Off)
        {
            return;
        }
        foreach (var file in FirstContact.DataFiles)
        {
            _reference.TryAdd(file, contact.Checksum(file));
        }
    }

    /// <summary>Finds a file on a case-sensitive file system the way Windows would.</summary>
    private static string? ResolveCase(string path)
    {
        if (File.Exists(path))
        {
            return path;
        }
        var dir = Path.GetDirectoryName(path);
        if (dir is null)
        {
            return null;
        }
        dir = Directory.Exists(dir) ? dir : ResolveCaseDirectory(dir);
        if (dir is null)
        {
            return null;
        }
        var name = Path.GetFileName(path);
        return Directory.EnumerateFiles(dir).FirstOrDefault(f =>
            string.Equals(Path.GetFileName(f), name, StringComparison.OrdinalIgnoreCase));
    }

    private static string? ResolveCaseDirectory(string dir)
    {
        var parent = Path.GetDirectoryName(dir);
        if (parent is null || !Directory.Exists(parent))
        {
            return null;
        }
        var name = Path.GetFileName(dir);
        return Directory.EnumerateDirectories(parent).FirstOrDefault(d =>
            string.Equals(Path.GetFileName(d), name, StringComparison.OrdinalIgnoreCase));
    }
}
