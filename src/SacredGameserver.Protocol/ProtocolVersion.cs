namespace SacredGameserver.Protocol;

/// <summary>
/// The version check both sides put in the LAN announcement, the first contact and the player data:
/// <c>game * tincat - tincat * 10</c> as a u16, where <c>game</c> is the game version as a number (Sacred Gold
/// 2.28 is 2028, gameserver.exe 0x493DF0) and <c>tincat</c> the build of tincat2.dll (28).
/// </summary>
public static class ProtocolVersion
{
    public const int SacredGold = 2028;

    /// <summary>SacredClosedNet.exe, the client for the lobby's Closed Net.</summary>
    public const int SacredClosedNet = 2025;
    public const int TinCatBuild = 28;

    public static ushort Check(int gameVersion = SacredGold, int tinCatBuild = TinCatBuild) =>
        unchecked((ushort)(gameVersion * tinCatBuild - tinCatBuild * 10));
}
