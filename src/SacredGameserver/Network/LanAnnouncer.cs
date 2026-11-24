using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using SacredGameserver.Logging;
using SacredGameserver.Protocol.Lan;

namespace SacredGameserver.Network;

/// <summary>
/// Broadcasts the session to the LAN game list, every two seconds and whenever it changes. Unlike the original
/// (one limited broadcast through whichever adapter Windows picks), it sends a directed broadcast on every IPv4
/// adapter carrying that adapter's own address, so the game shows up on VPN adapters too.
/// </summary>
public sealed class LanAnnouncer : IAsyncDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    private readonly int _port;
    private readonly IPAddress? _fixedAddress;
    private readonly Func<IPAddress, LanAnnouncement> _build;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private Socket? _socket;
    private Task? _loop;

    /// <param name="port">The LAN list's UDP port (2005).</param>
    /// <param name="fixedAddress">Announce only this address, through the matching adapter.</param>
    /// <param name="build">The current announcement for a given announced address.</param>
    public LanAnnouncer(int port, IPAddress? fixedAddress, Func<IPAddress, LanAnnouncement> build)
    {
        _port = port;
        _fixedAddress = fixedAddress;
        _build = build;
    }

    public void Start()
    {
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
        _loop = LoopAsync(_cts.Token);
        Log.Info($"Announcing the session on the LAN (udp {_port})");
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
        while (!token.IsCancellationRequested)
        {
            foreach (var (address, broadcast) in Targets())
            {
                try
                {
                    var datagram = _build(address).ToDatagram();
                    await _socket!.SendToAsync(datagram, SocketFlags.None, new IPEndPoint(broadcast, _port), token)
                        .ConfigureAwait(false);
                }
                catch (SocketException ex)
                {
                    Log.Debug($"LAN announcement via {address} failed: {ex.SocketErrorCode}");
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

    /// <summary>(announced address, broadcast address) for every usable IPv4 adapter.</summary>
    private IEnumerable<(IPAddress Address, IPAddress Broadcast)> Targets()
    {
        var found = false;
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }
            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask is null)
                {
                    continue;
                }
                if (_fixedAddress is not null && !ua.Address.Equals(_fixedAddress))
                {
                    continue;
                }
                found = true;
                yield return (ua.Address, DirectedBroadcast(ua.Address, ua.IPv4Mask));
            }
        }
        if (!found)
        {
            yield return (_fixedAddress ?? IPAddress.Loopback, IPAddress.Broadcast);
        }
    }

    private static IPAddress DirectedBroadcast(IPAddress address, IPAddress mask)
    {
        var a = address.GetAddressBytes();
        var m = mask.GetAddressBytes();
        for (var i = 0; i < 4; i++)
        {
            a[i] = (byte)(a[i] | ~m[i]);
        }
        return new IPAddress(a);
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
