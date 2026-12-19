using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;

namespace LanShare;

// Discovery supplies an address only. Both users must compare the number
// before either side can remember a certificate or share a screen.
public sealed record NearbyPairing(int PrefixLength, Func<IPAddress, string, CancellationToken, Task<bool>> Confirm)
{
    internal static ReadOnlySpan<byte> Version => "LNS5"u8;

    public static bool SameNetwork(IPAddress local, IPAddress peer, int prefix)
    {
        if (prefix is < 1 or > 32 || !LanAddress.IsPrivate(local) || !LanAddress.IsPrivate(peer)) return false;
        return (BinaryPrimitives.ReadUInt32BigEndian(local.GetAddressBytes()) >> (32 - prefix)) ==
               (BinaryPrimitives.ReadUInt32BigEndian(peer.GetAddressBytes()) >> (32 - prefix));
    }

    internal static async Task<string> ComparisonAsync(SslStream tls, CancellationToken token)
    {
        // Commit to the ordered TLS identities and a fresh host nonce before
        // learning the viewer's random contribution. One comparison per connection.
        var host = tls.IsServer ? tls.LocalCertificate! : tls.RemoteCertificate!;
        var viewer = tls.IsServer ? tls.RemoteCertificate! : tls.LocalCertificate!;
        byte[] context = [.. Version, .. host.GetCertHash(HashAlgorithmName.SHA256),
            .. viewer.GetCertHash(HashAlgorithmName.SHA256)];
        var hostRandom = new byte[32];
        var viewerRandom = new byte[32];
        if (tls.IsServer)
        {
            RandomNumberGenerator.Fill(hostRandom);
            await tls.WriteAsync(SHA256.HashData([.. context, .. hostRandom]), token);
            await tls.ReadExactlyAsync(viewerRandom, token);
            await tls.WriteAsync(hostRandom, token);
        }
        else
        {
            var commitment = new byte[32];
            await tls.ReadExactlyAsync(commitment, token);
            RandomNumberGenerator.Fill(viewerRandom);
            await tls.WriteAsync(viewerRandom, token);
            await tls.ReadExactlyAsync(hostRandom, token);
            if (!CryptographicOperations.FixedTimeEquals(commitment, SHA256.HashData([.. context, .. hostRandom])))
                throw new AuthenticationException("Could not verify the nearby pairing request.");
        }

        byte[] hash = SHA256.HashData([.. context, .. hostRandom, .. viewerRandom]);
        var value = BinaryPrimitives.ReadUInt64BigEndian(hash) % 100_000_000;
        return FormattableString.Invariant($"{value / 10000:D4}  {value % 10000:D4}");
    }

    internal async Task<bool> ConfirmAsync(SslStream tls, IPAddress peer, string number, CancellationToken token)
    {
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(token);
        var answer = new byte[1];
        var remote = tls.ReadExactlyAsync(answer, pending.Token).AsTask();
        var local = Confirm(peer, number, pending.Token);
        try
        {
            if (await Task.WhenAny(local, remote) == remote)
            {
                await remote;
                if (answer[0] != 1) return false;
            }
            bool match = await local.WaitAsync(pending.Token);
            await tls.WriteAsync(new byte[] { match ? (byte)1 : (byte)0 }, pending.Token);
            if (!match) return false;
            await remote;
            return answer[0] == 1;
        }
        finally { await pending.CancelAsync(); }
    }
}
