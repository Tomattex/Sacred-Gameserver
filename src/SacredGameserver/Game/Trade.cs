namespace SacredGameserver.Game;

public enum TradeState
{
    Idle = 0,

    /// <summary>Asked <see cref="Trade.Partner"/> for a trade and waits for the answer.</summary>
    Requested = 1,

    /// <summary>Accepted the current offers.</summary>
    Accepted = 2,

    /// <summary>Trading; the offers are not accepted.</summary>
    Trading = 3,

    /// <summary>The player's inventory can't take what the partner offers.</summary>
    CannotTake = 4,
}

/// <summary>A player's side of a trade, as the original keeps it in its player struct (+0x2D0..+0x518).</summary>
public sealed class Trade
{
    public const int MaxItems = 35;

    /// <summary>The trade grid the client sends after its item refs and gets back with the result (0x1AC bytes).</summary>
    public const int GridSize = 0x1AC;

    public TradeState State { get; set; }
    public int Partner { get; set; }

    /// <summary>When the request was made (player +0x2D8); a request goes unanswered for 10 s at most.</summary>
    public long RequestedAt { get; set; }

    public uint Gold { get; set; }
    public int[] Items { get; } = new int[MaxItems];
    public byte[] Grid { get; } = new byte[GridSize];

    public bool OffersAnything => Gold != 0 || Items.Any(r => r != 0);

    /// <summary>Back to idle; the offer stays.</summary>
    public void Stop()
    {
        State = TradeState.Idle;
        Partner = 0;
        RequestedAt = 0;
    }

    /// <summary>Back to idle with nothing offered.</summary>
    public void Clear()
    {
        Stop();
        Gold = 0;
        Array.Clear(Items);
        Array.Clear(Grid);
    }
}
