namespace SacredGameserver.Game;

/// <summary>Files of a Sacred folder, whose names differ in case between installations.</summary>
public static class GameFiles
{
    /// <summary>The path of a file such as <c>Pak\\Weapon.pak</c> in the folder, null if there is none.</summary>
    public static string? Find(string gameDirectory, string name) =>
        ResolveCase(Path.Combine([gameDirectory, .. name.Split('\\', '/')]));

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
