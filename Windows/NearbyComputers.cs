using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace Arcsec;

internal sealed record LanInterface(IPAddress Address, int PrefixLength)
{
    public static LanInterface[] Available() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up)
        .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Count != 0)
        .ThenByDescending(n => n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Where(a => LanAddress.IsPrivate(a.Address))
        .Select(a => new LanInterface(a.Address, a.PrefixLength)).DistinctBy(n => n.Address).ToArray();

    public bool Contains(IPAddress peer) => NearbyPairing.SameNetwork(Address, peer, PrefixLength);
}

internal sealed record NearbyComputer(string Name, IPAddress Address)
{
    public override string ToString() => $"{Name}    ·    {Address}";
}

// Only answer during an explicit pairing invitation. The name is a hint,
// never a credential. The viewer needs no listening port for broadcasts.
internal static class NearbyComputers
{
    // Keep the discovery protocol compatible with earlier viewers.
    private const string Header = "LANSHARE-PAIR/1 ";
    private static readonly byte[] Query = "LANSHARE-FIND/1"u8.ToArray();

    public static async Task RespondAsync(LanInterface network, CancellationToken token)
    {
        using var listener = new UdpClient(AddressFamily.InterNetwork) { ExclusiveAddressUse = true, Ttl = 1 };
        listener.Client.Bind(new IPEndPoint(IPAddress.Any, Session.Port));
        byte[] notice = Encoding.UTF8.GetBytes(Header + Environment.MachineName);
        while (true)
        {
            var packet = await listener.ReceiveAsync(token);
            var peer = packet.RemoteEndPoint;
            if (!packet.Buffer.AsSpan().SequenceEqual(Query) || !network.Contains(peer.Address) ||
                peer.Address.Equals(network.Address) || peer.Port == 0) continue;
            await listener.SendAsync(notice, peer, token);
        }
    }

    public static async Task BrowseAsync(LanInterface network, Action<NearbyComputer> found, CancellationToken token)
    {
        if (network.PrefixLength is < 1 or > 30) return;
        var bytes = network.Address.GetAddressBytes();
        uint hostBits = uint.MaxValue >> network.PrefixLength;
        BinaryPrimitives.WriteUInt32BigEndian(bytes, BinaryPrimitives.ReadUInt32BigEndian(bytes) | hostBits);
        var destination = new IPEndPoint(new IPAddress(bytes), Session.Port);
        using var socket = new UdpClient(new IPEndPoint(network.Address, 0)) { EnableBroadcast = true, Ttl = 1 };
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        var receive = socket.ReceiveAsync(token).AsTask();
        do
        {
            await socket.SendAsync(Query, destination, token);
            var tick = timer.WaitForNextTickAsync(token).AsTask();
            while (await Task.WhenAny(tick, receive) == receive)
            {
                var packet = await receive;
                receive = socket.ReceiveAsync(token).AsTask();
                var address = packet.RemoteEndPoint.Address;
                if (packet.RemoteEndPoint.Port != Session.Port || !network.Contains(address) ||
                    network.Address.Equals(address) || packet.Buffer.Length > 96 ||
                    !packet.Buffer.AsSpan().StartsWith("LANSHARE-PAIR/1 "u8)) continue;
                string name = Encoding.UTF8.GetString(packet.Buffer.AsSpan(Header.Length));
                if (name.Length is < 1 or > 63 || !name.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.')) continue;
                found(new NearbyComputer(name, address));
            }
            await tick;
        }
        while (!token.IsCancellationRequested);
    }
}
