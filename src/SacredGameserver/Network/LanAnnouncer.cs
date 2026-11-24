using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using SacredGameserver.Logging;
using SacredGameserver.Protocol.Lan;

namespace SacredGameserver.Network;

/// <summary>
/// Broadcasts the session to the LAN game list, every two seconds and whenever it changes. Like the original it
/// announces one address; the game lists a session once per (address, name), so announcing every adapter's
/// address would show it several times on a PC connected to several of those networks. The datagram goes out as a
/// directed broadcast on that address's adapter and as a limited broadcast.
/// </summary>
public sealed class LanAnnouncer : IAsyncDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    private readonly int _port;
    private readonly IPAddress _address;
    private readonly Func<IPAddress, LanAnnouncement> _build;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private Socket? _socket;
    private Task? _loop;

    /// <param name="port">The LAN list's UDP port (2005).</param>
    /// <param name="address">The address players are told to connect to.</param>
    /// <param name="build">The current announcement for that address.</param>
    public LanAnnouncer(int port, IPAddress address, Func<IPAddress, LanAnnouncement> build)
    {
        _port = port;
        _address = address;
        _build = build;
    }

    public void Start()
    {
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
        _loop = LoopAsync(_cts.Token);
        Log.Info($"Announcing the session on the LAN as {_address} (udp {_port})");
    }

    /// <summary>Sends an announcement now (players joined or left, settings changed).</summary>
    public void Poke()
    {
        if (_wake.CurrentCount == 0)
        {
            try
            {
                _wake.Release();
            }
            catch (SemaphoreFullException)
            {
            }
        }
    }

    private async Task LoopAsync(CancellationToken token)
    {
        var targets = new List<IPAddress> { IPAddress.Broadcast };
        if (DirectedBroadcast(_address) is { } directed)
        {
            targets.Add(directed);
        }
        while (!token.IsCancellationRequested)
        {
            var datagram = _build(_address).ToDatagram();
            foreach (var target in targets)
            {
                try
                {
                    await _socket!.SendToAsync(datagram, SocketFlags.None, new IPEndPoint(target, _port), token)
                        .ConfigureAwait(false);
                }
                catch (SocketException ex)
                {
                    Log.Debug($"LAN announcement to {target} failed: {ex.SocketErrorCode}");
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
            try
            {
                await _wake.WaitAsync(Interval, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>The broadcast address of the adapter that has <paramref name="address"/>, if any.</summary>
    private static IPAddress? DirectedBroadcast(IPAddress address)
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.Equals(address) && ua.IPv4Mask is { } mask)
                {
                    var a = address.GetAddressBytes();
                    var m = mask.GetAddressBytes();
                    for (var i = 0; i < 4; i++)
                    {
                        a[i] = (byte)(a[i] | ~m[i]);
                    }
                    return new IPAddress(a);
                }
            }
        }
        return null;
    }

    /// <summary>
    /// The address to announce when none is configured: an IPv4 address of an adapter that has a default gateway
    /// (the network the PC actually uses), else of any adapter that is up.
    /// </summary>
    public static IPAddress DetectAddress()
    {
        IPAddress? fallback = null;
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }
            var props = nic.GetIPProperties();
            var hasGateway = props.GatewayAddresses.Any(g =>
                g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
            foreach (var ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }
                if (hasGateway)
                {
                    return ua.Address;
                }
                fallback ??= ua.Address;
            }
        }
        return fallback ?? IPAddress.Loopback;
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            await _loop.ConfigureAwait(false);
        }
        _socket?.Dispose();
        _cts.Dispose();
    }
}
