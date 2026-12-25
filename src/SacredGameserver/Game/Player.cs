using System.Net;
using SacredGameserver.Protocol.Game;

namespace SacredGameserver.Game;

public enum PlayerState
{
    /// <summary>TinCat logon done, waiting for <see cref="MessageType.FirstContact"/>.</summary>
    Connected,

    /// <summary>First contact accepted; loading the world.</summary>
    Approved,

    /// <summary>In the world.</summary>
    InGame,

    /// <summary>Has left the game (player +0x7D); the connection stays until the client closes it.</summary>
    Leaving,
}

/// <summary>One of the 16 player slots. The slot number is also the player's hero object id.</summary>
public sealed class Player
{
    public Player(int slot, uint connectionId, IPEndPoint endPoint, long now)
    {
        Slot = slot;
        ConnectionId = connectionId;
        EndPoint = endPoint;
        ConnectedAt = LastReceive = LastActivity = now;
        Inventory = Inventory.Empty(slot);
    }

    public int Slot { get; }
    public uint ConnectionId { get; }
    public IPEndPoint EndPoint { get; }
    public PlayerState State { get; set; } = PlayerState.Connected;

    public int LobbyId { get; set; } = -1;
    public string Name { get; set; } = "";
    public byte DataFlow { get; set; }
    public byte HeroClass { get; set; }
    public byte HeroSlot { get; set; }
    public bool IsHost { get; set; }
    public bool PasswordAccepted { get; set; }
    public byte[] Hero { get; set; } = [];

    /// <summary>The accepted first contact.</summary>
    public FirstContact? Contact { get; set; }

    /// <summary>Closed Net: waiting for the character from the lobby since this time; 0 when not waiting.</summary>
    public long AwaitingCharacterSince { get; set; }

    /// <summary>Closed Net: the character as loaded from the lobby and kept up to date, to be saved back.</summary>
    public CharacterSave? Character { get; set; }

    /// <summary>Bit n-1 set: chat from player n is ignored.</summary>
    public uint ChatIgnoreMask { get; set; }

    public long ConnectedAt { get; }
    public long LastReceive { get; set; }

    /// <summary>Last message that counts as player activity (for the idle kick).</summary>
    public long LastActivity { get; set; }

    public bool IdleWarned { get; set; }

    /// <summary>The player's client reported a cheat (player +0x78).</summary>
    public bool CheatReported { get; set; }

    public int PasswordTries { get; set; }

    /// <summary>The sector the player is in, from its last 0x148 (the original reads it off the hero object).</summary>
    public int Sector { get; set; }

    /// <summary>The player's hero is in the world (0x00F, player +0x7A).</summary>
    public bool HeroInWorld { get; set; }

    /// <summary>When the player entered the world (0x017, 0x018).</summary>
    public long EnteredAt { get; set; }

    /// <summary>The hero moved since its last position went to the players far from it (player +0x79).</summary>
    public bool HeroMoved { get; set; }

    /// <summary>When the player left the game (<see cref="PlayerState.Leaving"/>).</summary>
    public long LeftAt { get; set; }

    public Trade Trade { get; } = new();

    /// <summary>The hero's main inventory and the second one (id 0x11), kept from the client's messages.</summary>
    public Inventory Inventory { get; set; }
    public Inventory SecondInventory { get; set; } = Inventory.Empty(0x11);

    /// <summary>Round trip of the last time sync, in milliseconds.</summary>
    public int RoundTrip { get; set; }

    public ushort LastInSequence { get; set; }
    public ushort OutSequence { get; set; }

    /// <summary>Messages queued for the next flush, already carrying their header.</summary>
    public List<byte[]> Outbox { get; } = [];
    public int OutboxBytes { get; set; }

    /// <summary>Accepted and not leaving: the player takes part in the session.</summary>
    public bool IsReady => State is PlayerState.Approved or PlayerState.InGame;

    public override string ToString() => Name.Length > 0 ? $"#{Slot} {Name}" : $"#{Slot}";
}
