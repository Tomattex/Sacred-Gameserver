using System.Buffers.Binary;
using SacredGameserver.Logging;
using SacredGameserver.Protocol.Game;

namespace SacredGameserver.Game;

/// <summary>
/// Trades between two players, run by the server (0x4C850E). Every 0x198 starts {u32 partner slot, u32 step}; a
/// client drops one whose origin is not the slot in its first dword, so what the server sends carries the other
/// player in both (or 0 in both). Items change hands afterwards between the clients: the receiver asks for each
/// with 0x172 and places it with 0x13F.
/// </summary>
public sealed partial class GameSession
{
    private const ushort TradeMessage = 0x198;

    // Steps: 0x20..0x30 from the clients, the rest the server's answers.
    private const uint TradeRequest = 0x20;
    private const uint TradeAccept = 0x21;
    private const uint TradeCancel = 0x22;
    private const uint TradeTimeout = 0x23;
    private const uint TradeBusy = 0x24;
    private const uint TradeOpened = 0x25;
    private const uint TradeItems = 0x26;
    private const uint TradeGold = 0x27;
    private const uint TradeOfferAccepted = 0x28;
    private const uint TradeYouAccepted = 0x29;
    private const uint TradeOfferOpen = 0x2A;
    private const uint TradeYouOpen = 0x2B;
    private const uint TradePartnerFull = 0x2C;
    private const uint TradeYouFull = 0x2D;
    private const uint TradeRecheck = 0x2E;
    private const uint TradeDone = 0x2F;
    private const uint TradeExit = 0x30;
    private const uint TradeClosed = 0x31;

    /// <summary>An unanswered request times out after this long (0x4DC8A6).</summary>
    private const int TradeRequestTimeout = 10000;

    private const int TradeResultSize = 0x1C0;

    private void OnTrade(Player sender, ReadOnlySpan<byte> body)
    {
        if (body.Length < 8)
        {
            return;
        }
        var slot = BinaryPrimitives.ReadInt32LittleEndian(body);
        var step = BinaryPrimitives.ReadUInt32LittleEndian(body[4..]);
        var s = sender.Trade;
        if (slot is < 1 or > 16 || _slots[slot] is not { State: PlayerState.InGame } partner)
        {
            // 0x4C9570: the sender stops trading and is told the trade is closed.
            Log.Debug($"{sender}: trade step 0x{step:X2} with an invalid partner #{slot}");
            s.Stop();
            SendTradeStep(sender, slot, TradeClosed);
            if (slot is >= 1 and <= 16 && _slots[slot] is { IsReady: true } other)
            {
                RelayTrade(other, body, 0);
            }
            return;
        }
        var p = partner.Trade;
        var offering = s.State == TradeState.Trading && p.State is TradeState.Accepted or TradeState.Trading or TradeState.CannotTake;
        switch (step)
        {
            case TradeRequest when s.State != TradeState.Idle:
                Log.Debug($"{sender} cannot initiate a trade");
                break;
            case TradeRequest when p.State != TradeState.Idle:
                SendTradeStep(sender, slot, TradeBusy);
                break;
            case TradeRequest:
                s.State = TradeState.Requested;
                s.Partner = slot;
                s.RequestedAt = Ticks;
                RelayTrade(partner, body, sender.Slot);
                Log.Info($"{sender} asks {partner} for a trade");
                break;

            case TradeAccept when p.State == TradeState.Requested:
                foreach (var (side, other) in new[] { (s, slot), (p, sender.Slot) })
                {
                    side.Clear();
                    side.State = TradeState.Trading;
                    side.Partner = other;
                }
                SendTradeStep(sender, slot, TradeOpened);
                SendTradeStep(partner, sender.Slot, TradeOpened);
                Log.Info($"{sender} and {partner} trade");
                break;

            case TradeCancel when s.State == TradeState.Requested:
                s.Stop();
                SendTradeStep(sender, slot, TradeClosed);
                RelayTrade(partner, body, 0);
                break;

            case TradeTimeout when s.State == TradeState.Requested:
                s.Stop();
                RelayTrade(sender, body, 0);
                RelayTrade(partner, body, 0);
                break;

            case TradeItems when offering && body.Length >= 12:
            {
                var count = BinaryPrimitives.ReadInt32LittleEndian(body[8..]);
                Array.Clear(s.Items);
                var listed = (int)Math.Clamp((body.Length - 12L) / 4, 0, Math.Max(count, 0));
                for (var i = 0; i < Math.Min(listed, Trade.MaxItems); i++)
                {
                    s.Items[i] = BinaryPrimitives.ReadInt32LittleEndian(body[(12 + i * 4)..]);
                }
                var grid = body[(12 + listed * 4)..];
                grid[..Math.Min(grid.Length, Trade.GridSize)].CopyTo(s.Grid);
                // A new offer cancels the partner's acceptance.
                var takes = CanTake(partner, s);
                p.State = takes ? TradeState.Trading : TradeState.CannotTake;
                SendTradeStep(sender, slot, takes ? TradeOfferOpen : TradePartnerFull);
                SendTradeStep(partner, sender.Slot, takes ? TradeYouOpen : TradeYouFull);
                RelayTrade(partner, body, sender.Slot);
                break;
            }

            case TradeGold when offering && body.Length >= 12:
                s.Gold = BinaryPrimitives.ReadUInt32LittleEndian(body[8..]);
                if (p.State == TradeState.Accepted)
                {
                    p.State = TradeState.Trading;
                    SendTradeStep(sender, slot, TradeOfferOpen);
                }
                RelayTrade(partner, body, sender.Slot);
                break;

            case TradeOfferAccepted when s.State == TradeState.Trading:
                s.State = TradeState.Accepted;
                SendTradeStep(sender, slot, TradeYouAccepted);
                RelayTrade(partner, body, sender.Slot);
                if (p.State == TradeState.Accepted)
                {
                    FinishTrade(sender, partner);
                }
                break;

            case TradeOfferOpen when s.State == TradeState.Accepted:
                s.State = TradeState.Trading;
                SendTradeStep(sender, slot, TradeYouOpen);
                RelayTrade(partner, body, sender.Slot);
                break;

            case TradeRecheck when s.State is TradeState.Accepted or TradeState.Trading or TradeState.CannotTake:
                if (!CanTake(sender, p))
                {
                    s.State = TradeState.CannotTake;
                }
                else if (s.State == TradeState.CannotTake)
                {
                    s.State = TradeState.Trading;
                }
                var (own, others) = s.State switch
                {
                    TradeState.CannotTake => (TradeYouFull, TradePartnerFull),
                    TradeState.Accepted => (TradeYouAccepted, TradeOfferAccepted),
                    _ => (TradeYouOpen, TradeOfferOpen),
                };
                SendTradeStep(sender, slot, own);
                SendTradeStep(partner, sender.Slot, others);
                break;

            case TradeExit when s.State is TradeState.Accepted or TradeState.Trading or TradeState.CannotTake:
                s.Clear();
                p.Clear();
                SendTradeStep(sender, slot, TradeClosed);
                SendTradeStep(partner, sender.Slot, TradeClosed);
                break;

            default:
                Log.Debug($"{sender}: trade step 0x{step:X2} with {partner} ignored ({s.State}, {p.State})");
                break;
        }
    }

    /// <summary>
    /// Whether a player's main inventory takes all the items of an offer at once (0x45C010). The original tries it
    /// on the inventory itself, so every item that finds a place ends up carried and out of its owner's inventory.
    /// </summary>
    private bool CanTake(Player player, Trade offer)
    {
        var fitted = new List<int>();
        var fits = player.Inventory.Fits(
            offer.Items.Where(_world.Contains).Select(r => (r, _world.TypeOf(r) ?? 0)).ToList(), fitted);
        foreach (var item in fitted)
        {
            Carry(item, 0);
        }
        return fits;
    }

    /// <summary>
    /// Both accepted (0x4C8CBE): each gets 0x198 {u32 other, 0x2F, u32 gold received, u32 gold given, the other's
    /// trade grid, u32 0}. With nothing offered on either side the trade just closes. The last accepter's items are
    /// checked first; the trade ends without a word over one that can't exist.
    /// </summary>
    private void FinishTrade(Player last, Player first)
    {
        if (!last.Trade.OffersAnything && !first.Trade.OffersAnything)
        {
            SendTradeStep(last, first.Slot, TradeClosed);
            SendTradeStep(first, last.Slot, TradeClosed);
        }
        else if (last.Trade.Items.All(item => item == 0 || CheckItem(last, item)))
        {
            foreach (var (to, from) in new[] { (last, first), (first, last) })
            {
                var result = new byte[TradeResultSize];
                BinaryPrimitives.WriteInt32LittleEndian(result, from.Slot);
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), TradeDone);
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8), from.Trade.Gold);
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(12), to.Trade.Gold);
                from.Trade.Grid.CopyTo(result, 16);
                Send(to, TradeMessage, result, from.Slot);
            }
            Log.Info($"Finalized trade between {last} ({last.Trade.Gold} gold, items {string.Join(" ", last.Trade.Items.Where(r => r != 0))}) " +
                $"and {first} ({first.Trade.Gold} gold, items {string.Join(" ", first.Trade.Items.Where(r => r != 0))})");
        }
        last.Trade.Clear();
        first.Trade.Clear();
    }

    /// <summary>
    /// A request unanswered for 10 s times out (0x4DC8A6): the server acts as if the requester sent
    /// {partner, 0x23}.
    /// </summary>
    private void CheckTradeRequests(long now)
    {
        Span<byte> body = stackalloc byte[8];
        foreach (var p in Players.Where(p => p.State == PlayerState.InGame).ToList())
        {
            if (p.Trade.State == TradeState.Requested && now - p.Trade.RequestedAt > TradeRequestTimeout)
            {
                BinaryPrimitives.WriteInt32LittleEndian(body, p.Trade.Partner);
                BinaryPrimitives.WriteUInt32LittleEndian(body[4..], TradeTimeout);
                OnTrade(p, body);
            }
        }
    }

    /// <summary>
    /// A player leaving the game (0x4CA673) closes the trade of the partner that trades with it: 0x198 {leaver,
    /// 0x31} in the leaver's name.
    /// </summary>
    private void EndTrade(Player leaver)
    {
        if (leaver.Trade.State != TradeState.Idle && leaver.Trade.Partner is >= 1 and <= 16 &&
            _slots[leaver.Trade.Partner] is { State: PlayerState.InGame } partner && partner.Trade.Partner == leaver.Slot)
        {
            partner.Trade.Stop();
            SendTradeStep(partner, leaver.Slot, TradeClosed);
        }
        leaver.Trade.Stop();
    }

    /// <summary>0x198 {u32 slot, u32 step} with origin <paramref name="slot"/>.</summary>
    private void SendTradeStep(Player to, int slot, uint step)
    {
        Span<byte> body = stackalloc byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(body, slot);
        BinaryPrimitives.WriteUInt32LittleEndian(body[4..], step);
        Send(to, TradeMessage, body, slot & 0x1F);
    }

    /// <summary>A client's 0x198 passed on with <paramref name="slot"/> in its first dword and as its origin.</summary>
    private void RelayTrade(Player to, ReadOnlySpan<byte> body, int slot)
    {
        var copy = body.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(copy, slot);
        Send(to, TradeMessage, copy, slot);
    }
}
