using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace Arcsec;

// LNI2 returns signed frame numbers. LNI3 also negotiates a bidirectional
// media socket. Only the TLS channel can refresh an input grant.
internal sealed class DirectReceipts : IDisposable
{
    private readonly UdpClient socket;
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
    public DirectVideo? Video { get; private set; }

    private DirectReceipts(UdpClient socket) => this.socket = socket;

    public static async Task<DirectReceipts?> OpenAsync(SslStream tls, bool video, CancellationToken stop,
        byte[]? retryCandidates = null, Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? write = null,
        (IPAddress Host, IPAddress Viewer)? lan = null, bool detailed = false)
    {
        DirectReceipts? direct = null;
        IPEndPoint? address = null;
        try
        {
            try
            {
                if (lan is { } local)
                {
                    direct = new DirectReceipts(new UdpClient(new IPEndPoint(local.Host, 0)));
                    address = (IPEndPoint)direct.socket.Client.LocalEndPoint!;
                }
                else
                {
                    direct = new DirectReceipts(new UdpClient(0));
                    address = await direct.DiscoverAsync(stop);
                }
            }
            catch (SocketException) { }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
            if (video)
            {
                write ??= tls.WriteAsync;
                var candidates = retryCandidates ?? new byte[12];
                if (retryCandidates is null)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    timeout.CancelAfter(TimeSpan.FromSeconds(6));
                    await tls.ReadExactlyAsync(candidates, timeout.Token);
                }
                var peer = DirectVideo.Endpoint(candidates);
                bool valid = lan is { } network
                    ? peer.Port > 1023 && peer.Address.Equals(network.Viewer)
                    : address is not null && DirectVideo.IsPublic(address) && DirectVideo.IsPublic(peer);
                if (address is null || !AesGcm.IsSupported || !valid)
                {
                    // A zero port still declines the offer for older viewers.
                    // No keys are present in a declined offer.
                    var refusal = new byte[76];
                    if (lan is null)
                        refusal[^1] = (byte)(address is null ? 1 : !DirectVideo.IsPublic(address) ? 2 :
                            !DirectVideo.IsPublic(peer) ? 3 : 4);
                    await write(refusal, stop);
                    return null;
                }
                direct!.Video = await DirectVideo.NegotiateAsync(write, direct.socket, direct.key, address, peer,
                    DirectVideo.Endpoint(candidates.AsSpan(6)), stop, detailed, tryIrohNext: detailed && retryCandidates is null);
                if (direct.Video is null) return null;
            }
            else if (address is null)
            {
                await tls.WriteAsync(new byte[6], stop);
                return null;
            }
            else if (!await direct!.OfferAsync(tls, address, stop)) return null;
            var connected = direct;
            direct = null;
            return connected;
        }
        finally { direct?.Dispose(); }
    }

    // Both sides opt in over authenticated TLS after the independent UDP
    // mapping fails. Only the local transport can choose the bridge port.
    internal static async Task<DirectReceipts?> OpenIrohAsync(SslStream tls, TcpClient client,
        Func<ushort, ushort, ushort, ushort> bind, CancellationToken stop)
    {
        var available = new byte[1];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        await tls.ReadExactlyAsync(available, timeout.Token);
        if (available[0] != 1) return null;
        DirectReceipts? direct = null;
        try
        {
            ushort port = 0;
            try
            {
                direct = new DirectReceipts(new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)));
                port = bind((ushort)((IPEndPoint)client.Client.RemoteEndPoint!).Port,
                    (ushort)((IPEndPoint)client.Client.LocalEndPoint!).Port,
                    (ushort)((IPEndPoint)direct.socket.Client.LocalEndPoint!).Port);
            }
            catch (SocketException) { }
            if (port <= 1023 || !AesGcm.IsSupported)
            {
                await tls.WriteAsync(new byte[76], stop);
                return null;
            }
            direct!.Video = await DirectVideo.NegotiateAsync(tls.WriteAsync, direct.socket, direct.key,
                null, new IPEndPoint(IPAddress.Loopback, port), null, stop, detailed: true);
            if (direct.Video is null) return null;
            var connected = direct;
            direct = null;
            return connected;
        }
        finally { direct?.Dispose(); }
    }

    // RFC 8489 IPv4 Binding request, with a new transaction ID per connection.
    private async Task<IPEndPoint?> DiscoverAsync(CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(800);
        var token = timeout.Token;
        var addresses = await Dns.GetHostAddressesAsync("stun.cloudflare.com", AddressFamily.InterNetwork, token);
        if (addresses.Length == 0) return null;
        var server = new IPEndPoint(addresses[0], 3478);
        byte[] request = new byte[20];
        request[1] = 1;
        BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(4), 0x2112a442);
        RandomNumberGenerator.Fill(request.AsSpan(8));
        // Retry a lost binding request once within the original deadline.
        using var first = CancellationTokenSource.CreateLinkedTokenSource(token);
        first.CancelAfter(400);
        for (int i = 0; ; i++)
        {
            await socket.SendAsync(request, server, token);
            try
            {
                var reply = await socket.ReceiveAsync(i == 0 ? first.Token : token);
                return reply.RemoteEndPoint.Equals(server) ? MappedAddress(reply.Buffer, request) : null;
            }
            catch (OperationCanceledException) when (i == 0 && !token.IsCancellationRequested) { }
        }
    }

    private static IPEndPoint? MappedAddress(ReadOnlySpan<byte> reply, ReadOnlySpan<byte> request)
    {
        if (reply.Length < 20 || BinaryPrimitives.ReadUInt16BigEndian(reply) != 0x0101 ||
            BinaryPrimitives.ReadUInt16BigEndian(reply[2..]) != reply.Length - 20 ||
            !reply[4..20].SequenceEqual(request[4..20])) return null;
        var attributes = reply[20..];
        while (attributes.Length >= 4)
        {
            int length = BinaryPrimitives.ReadUInt16BigEndian(attributes[2..]);
            int padded = (length + 3) & ~3;
            if (padded > attributes.Length - 4) return null;
            if (BinaryPrimitives.ReadUInt16BigEndian(attributes) == 0x20 && length == 8 && attributes[5] == 1)
            {
                int port = BinaryPrimitives.ReadUInt16BigEndian(attributes[6..]) ^ 0x2112;
                Span<byte> ip = stackalloc byte[4];
                for (int i = 0; i < 4; i++) ip[i] = (byte)(attributes[8+i] ^ request[4+i]);
                return port > 1023 ? new IPEndPoint(new IPAddress(ip), port) : null;
            }
            attributes = attributes[(4 + padded)..];
        }
        return null;
    }

    private async Task<bool> OfferAsync(SslStream tls, IPEndPoint address, CancellationToken stop)
    {
        var endpoint = new byte[6];
        address.Address.TryWriteBytes(endpoint, out _);
        BinaryPrimitives.WriteUInt16BigEndian(endpoint.AsSpan(4), (ushort)address.Port);
        await tls.WriteAsync(endpoint, stop);
        await tls.WriteAsync(key, stop);
        bool connected = false;
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(stop);
        probe.CancelAfter(900);
        try
        {
            var packet = await socket.ReceiveAsync(probe.Token);
            if (Verify(packet.Buffer) == 0)
            {
                socket.Connect(packet.RemoteEndPoint);
                connected = true;
            }
        }
        catch (SocketException) { }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
        await tls.WriteAsync(new byte[] { connected ? (byte)1 : (byte)0 }, stop);
        return connected;
    }

    private uint? Verify(ReadOnlySpan<byte> packet)
    {
        if (packet.Length != 36) return null;
        Span<byte> signature = stackalloc byte[32];
        HMACSHA256.HashData(key, packet[..4], signature);
        return CryptographicOperations.FixedTimeEquals(signature, packet[4..])
            ? BinaryPrimitives.ReadUInt32BigEndian(packet) : null;
    }

    public async Task ListenAsync(Action<uint> received, CancellationToken stop)
    {
        if (Video is null) await ReadAsync(received, stop);
        else
        {
            try
            {
                await Session.RunDuplexAsync(Video.RunRepairsAsync, ct => ReadAsync(received, ct), stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    private async Task ReadAsync(Action<uint> received, CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    var bytes = (await socket.ReceiveAsync(stop)).Buffer;
                    if (Verify(bytes) is uint id && id > 0) received(id);
                    else if (Video is not null && bytes.Length == 37 && bytes[4] <= (Video.PathTiming ? 3 : 1) &&
                        CryptographicOperations.FixedTimeEquals(bytes.AsSpan(5),
                            HMACSHA256.HashData(key, bytes.AsSpan(0, 5))))
                    {
                        uint arrived = BinaryPrimitives.ReadUInt32BigEndian(bytes);
                        Video.Arrived(arrived, (bytes[4] & 1) != 0, (bytes[4] & 2) != 0);
                        received(arrived);
                    }
                    else if (Video is not null && bytes.Length == 40 &&
                        CryptographicOperations.FixedTimeEquals(bytes.AsSpan(8),
                            HMACSHA256.HashData(key, bytes.AsSpan(0, 8))))
                        await Video.HandleRequestAsync(BinaryPrimitives.ReadUInt32BigEndian(bytes),
                            BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(4)), stop);
                    // A challenge cannot acknowledge a frame or change the route.
                    // During handoff also sign the last original UDP sequence.
                    else if (Video is not null && bytes.Length == 41 && bytes[0] is 2 or 4 &&
                        CryptographicOperations.FixedTimeEquals(bytes.AsSpan(9),
                            HMACSHA256.HashData(key, bytes.AsSpan(0, 9))))
                    {
                        if (bytes[0] == 4)
                        {
                            uint boundary = Video.SuspendedAfter;
                            if (boundary == 0) continue;
                            Array.Resize(ref bytes, 45);
                            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(9), boundary);
                        }
                        bytes[0]++;
                        HMACSHA256.HashData(key, bytes.AsSpan(0, bytes.Length - 32), bytes.AsSpan(bytes.Length - 32));
                        await socket.SendAsync(bytes.AsMemory(), stop);
                    }
                }
                catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionReset
                    or SocketError.ConnectionRefused or SocketError.NetworkUnreachable or SocketError.HostUnreachable)
                {
                    await Task.Delay(100, stop);
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (SocketException) { } // TLS continues on network changes.
    }

    public void Dispose()
    {
        socket.Dispose();
        Video?.Dispose();
        CryptographicOperations.ZeroMemory(key);
    }
}

// Verify direct video alongside TLS playback, either on the saved LAN
// connection or after an Internet route failed. Only the picture writer writes TLS.
internal sealed class DirectRetry((IPAddress Host, IPAddress Viewer)? lan = null, bool detailed = false) : IDisposable
{
    private readonly Channel<byte[]> attempts = Channel.CreateBounded<byte[]>(1);
    private readonly byte[] candidate = new byte[12];
    private int cursor;
    private DirectReceipts? active;
    private sealed record Reply(byte[] Record, TaskCompletionSource Sent);
    private volatile Reply? pending;

    public void Candidate(RemoteInput input, bool android)
    {
        if (lan is not null && !android) return;
        int part = input.Kind - InputKind.RetryCandidate1;
        if (part == 0) cursor = 0;
        if (part != cursor) return;
        BinaryPrimitives.WriteUInt32BigEndian(candidate.AsSpan(part * 4), input.ReceivedFrameCount);
        if (++cursor == 3) attempts.Writer.TryWrite((byte[])candidate.Clone());
    }

    private async ValueTask QueueAsync(ReadOnlyMemory<byte> payload, CancellationToken stop)
    {
        // Zero picture size followed by negative length distinguishes an offer
        // or verdict from the positive next-picture marker used for handoff.
        var reply = new Reply(new byte[8 + payload.Length], new(TaskCreationOptions.RunContinuationsAsynchronously));
        BinaryPrimitives.WriteInt32BigEndian(reply.Record.AsSpan(4), -payload.Length);
        payload.CopyTo(reply.Record.AsMemory(8));
        pending = reply;
        await reply.Sent.Task.WaitAsync(stop);
    }

    public async ValueTask WritePendingAsync(SslStream tls, CancellationToken stop)
    {
        if (pending is not { } reply) return;
        pending = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            await tls.WriteAsync(reply.Record, deadline.Token);
            reply.Sent.TrySetResult();
        }
        finally { CryptographicOperations.ZeroMemory(reply.Record); }
    }

    public async Task RunAsync(SslStream tls, Action<DirectVideo> attach, Action<uint> arrived, CancellationToken stop)
    {
        try
        {
            while (true)
            {
                var addresses = await attempts.Reader.ReadAsync(stop);
                active = await DirectReceipts.OpenAsync(tls, true, stop, addresses, QueueAsync, lan, detailed);
                if (active?.Video is { } video)
                {
                    attach(video);
                    await active.ListenAsync(arrived, stop);
                    return;
                }
                await Task.Delay(2000, stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        active?.Dispose();
        if (pending is { } reply) CryptographicOperations.ZeroMemory(reply.Record);
    }
}
