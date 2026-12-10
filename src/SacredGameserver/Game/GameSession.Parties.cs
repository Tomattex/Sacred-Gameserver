using System.Buffers.Binary;
using SacredGameserver.Logging;
using SacredGameserver.Protocol.Game;

namespace SacredGameserver.Game;

/// <summary>Parties: joining, inviting and leaving (0x138, 0x139, 0x13B), each answered with 0x13A.</summary>
public sealed partial class GameSession
{
    private const ushort JoinParty = 0x138;
    private const ushort InviteToParty = 0x139;
    private const ushort PartyInfo = 0x13A;
    private const ushort LeaveParty = 0x13B;

    /// <summary>Where the calendar 0x00B carries the party info (0x4D42BC).</summary>
    private const int CalendarPartyInfo = 0x1B4;

    private Parties _parties = new();

    /// <summary>0x138 {u32 team}: the sender joins a team (0x4C6D0B); every other player gets the message.</summary>
    private void OnJoinParty(Player player, GameMessage message)
    {
        if (message.Body.Length < 4)
        {
            return;
        }
        var team = BinaryPrimitives.ReadInt32LittleEndian(message.Body);
        _parties.Join(player.Slot, team);
        _parties.ClearInvitations(player.Slot);
        Multicast(message.Type, message.Body, OriginOf(player, message), p => p != player);
        SendPartyInfo(player);
        Log.Info($"Player #{player.Slot} joins team #{team}");
    }

    /// <summary>0x139 {u32 slot, ...}: the sender invites that player (0x4C6C60), who alone gets the message.</summary>
    private void OnInviteToParty(Player player, GameMessage message)
    {
        if (message.Body.Length < 4)
        {
            return;
        }
        var target = BinaryPrimitives.ReadInt32LittleEndian(message.Body);
        _parties.Invite(target, player.Slot);
        if (target is >= 1 and <= 16 && _slots[target] is { IsReady: true } invited)
        {
            Send(invited, message.Type, message.Body, player.Slot);
        }
        SendPartyInfo(player);
        Log.Info($"Player #{player.Slot} has invited player #{target} to join his team");
    }

    /// <summary>
    /// 0x13B {u32 team, u32 slot}: that player leaves its team (0x4C6DCE), whoever sends it; every other player gets
    /// the message.
    /// </summary>
    private void OnLeaveParty(Player player, GameMessage message)
    {
        if (message.Body.Length < 8)
        {
            return;
        }
        var team = BinaryPrimitives.ReadInt32LittleEndian(message.Body);
        var slot = BinaryPrimitives.ReadInt32LittleEndian(message.Body[4..]);
        _parties.Leave(slot);
        _parties.ClearInvitations(slot);
        Multicast(message.Type, message.Body, OriginOf(player, message), p => p != player);
        Log.Info($"Player #{slot} leaves team #{team}");
        SendPartyInfo(player);
    }

    /// <summary>0x13A: the teams and the player's invitations, origin 0.</summary>
    private void SendPartyInfo(Player player)
    {
        Span<byte> info = stackalloc byte[Parties.InfoSize];
        _parties.Write(info, player.Slot);
        Send(player, PartyInfo, info);
    }
}
