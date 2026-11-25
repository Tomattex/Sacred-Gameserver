using System.Buffers.Binary;
using SacredGameserver.Logging;
using SacredGameserver.Protocol.Game;

namespace SacredGameserver.Game;

/// <summary>
/// The original's cheat checks. It has no switch for them; here <see cref="Configuration.ServerOptions.Insecure"/>
/// turns them off.
/// </summary>
public sealed partial class GameSession
{
    /// <summary>Leave and kick reason of a detected cheat (0x4CA4F9, 0x4CEE0B).</summary>
    private const int CheatReason = 7;

    /// <summary>Kick reason of a hero whose class changed (0x4CEF4C).</summary>
    private const int ClassChangeReason = 13;

    /// <summary>UI_ERROR_CHEATERKICK, in 0x009 to the other players: the sender was kicked for cheating.</summary>
    private const uint CheaterKickError = 0x6B;

    /// <summary>Hero object types are below this; creatures start here.</summary>
    private const uint FirstCreatureType = 0x20;

    // The Vampiress and her bat form.
    private const uint Vampiress = 6;
    private const uint VampiressBat = 7;

    /// <summary>
    /// First contact (0x4EB4A5): the hero's level must be inside the session's bracket, unless the client asks to
    /// skip that (+0x009), and a hardcore hero must not have died.
    /// </summary>
    private bool MeetsLevelRequirements(FirstContact contact) =>
        _options.Insecure ||
        (contact.SkipLevelCheck || _brackets.Admits(contact.HeroLevel, _options.Level)) && !(contact.Hardcore && contact.HeroDied);

    /// <summary>
    /// A client leaving with reason 7 detected a cheat itself (0x4CA50F): the others get 0x009 {0x6B} in its name,
    /// once per player. The original leaves out lobby ids 1..38 and players without one (-1).
    /// </summary>
    private void OnCheatReported(Player player)
    {
        if (player.CheatReported || player.LobbyId is not (0 or > 38))
        {
            return;
        }
        player.CheatReported = true;
        Log.Warning($"*** CHEATER DETECTED: #{player.Slot}! *** (reported by its client)");
        Broadcast(MessageType.Error, BitConverter.GetBytes(CheaterKickError), player.Slot);
    }

    /// <summary>
    /// A create or update of a hero (refs 1..16, 0x4CECBE): a hero's type must stay a hero type, or its player is
    /// kicked as a cheater (reason 7); and it must stay the type the hero was created with, except for the
    /// Vampiress' forms, or its player is kicked (reason 13). Returns false when the message is dropped.
    /// </summary>
    private bool CheckHeroType(ushort messageType, ReadOnlySpan<byte> body)
    {
        var reference = BinaryPrimitives.ReadInt32LittleEndian(body);
        if (_options.Insecure || reference is < 1 or > 16 || body.Length < 8 ||
            !(WorldCache.IsCreate(messageType) || WorldCache.IsUpdate(messageType)) ||
            _slots[reference] is not { IsReady: true } owner)
        {
            return true;
        }
        var type = WorldCache.DataType(messageType, body)!.Value;
        if (type >= FirstCreatureType && messageType != WorldCache.CreateOther)
        {
            Log.Warning($"*** CHEATER DETECTED: #{reference}! *** (Illegal change of character type to {type})");
            Broadcast(MessageType.Error, BitConverter.GetBytes(CheaterKickError), reference);
            KickWithReason(owner, CheatReason);
            return false;
        }
        if (WorldCache.IsUpdate(messageType) && _world.CreatedType(reference) is { } created &&
            type != created && type != Vampiress && !(type == VampiressBat && created == Vampiress) && created != VampiressBat)
        {
            Log.Warning($"#{reference} kicked from the game: its hero changed from type {created} to {type}");
            KickWithReason(owner, ClassChangeReason);
            return false;
        }
        return true;
    }

    /// <summary>
    /// Throws a player out with a reason code (0x4D6AC0): 0x157 {reason} to it, 0x150 {reason} in its name to the
    /// others, and its connection is closed.
    /// </summary>
    private void KickWithReason(Player player, int reason)
    {
        Send(player, MessageType.Kick, BitConverter.GetBytes(reason));
        RemovePlayer(player, $"kicked (reason {reason})", notifyConnection: true, leaveReason: reason);
    }
}
