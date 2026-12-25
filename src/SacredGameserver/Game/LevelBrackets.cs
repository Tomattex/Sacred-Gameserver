using System.Buffers.Binary;
using SacredGameserver.Configuration;
using SacredGameserver.Logging;

namespace SacredGameserver.Game;

/// <summary>
/// The hero levels a session admits (0x4EE080): bronze 1..B, silver A..C, gold B..D, platinum C..E, niobium D and
/// up, A..E being the five u32 at <c>Bin\Balance.bin</c> +0x9B8 (20, 60, 100, 140 and 180 in the game's own).
/// </summary>
public sealed class LevelBrackets
{
    private const int BalanceOffset = 0x9B8;

    public static readonly LevelBrackets Vanilla = new([20, 60, 100, 140, 180]);

    private readonly uint[] _limits;

    private LevelBrackets(uint[] limits)
    {
        _limits = limits;
    }

    /// <summary>The limits in the game folder's Balance.bin, or the vanilla ones without it.</summary>
    public static LevelBrackets Load(string? gameDirectory)
    {
        if (gameDirectory is null)
        {
            return Vanilla;
        }
        var path = GameFiles.Find(gameDirectory, "Bin/Balance.bin") ?? Path.Combine(gameDirectory, "Bin", "Balance.bin");
        try
        {
            var data = File.ReadAllBytes(path);
            if (data.Length >= BalanceOffset + 20)
            {
                var limits = new uint[5];
                for (var i = 0; i < limits.Length; i++)
                {
                    limits[i] = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(BalanceOffset + i * 4));
                }
                return new LevelBrackets(limits);
            }
            Log.Warning($"{path} is too short for the level brackets; using the vanilla ones");
        }
        catch (IOException ex)
        {
            Log.Warning($"Cannot read the level brackets from {path} ({ex.Message}); using the vanilla ones");
        }
        return Vanilla;
    }

    public bool Admits(uint level, SessionLevel session) => session switch
    {
        SessionLevel.Silver => level >= _limits[0] && level <= _limits[2],
        SessionLevel.Gold => level >= _limits[1] && level <= _limits[3],
        SessionLevel.Platinum => level >= _limits[2] && level <= _limits[4],
        SessionLevel.Niobium => level >= _limits[3],
        _ => level >= 1 && level <= _limits[1],
    };
}
