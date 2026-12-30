using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Arcsec;

// The transport forwards a single iroh stream per connection to this dedicated
// loopback port. The same TLS checks run for every connection and reconnect.
internal sealed class InternetRelay : IAsyncDisposable
{
    [DllImport("arcsec_net", CallingConvention = CallingConvention.Cdecl)]
    private static extern int arcsec_host(byte[] seed, byte[] access, ushort port, [Out] byte[] id);
    [DllImport("arcsec_net", CallingConvention = CallingConvention.Cdecl)]
    private static extern void arcsec_stop();
    [DllImport("arcsec_net", CallingConvention = CallingConvention.Cdecl)]
    internal static extern ushort arcsec_media(ushort bridge, ushort app, ushort udp);

    public TcpListener Listener { get; } = new(IPAddress.Loopback, 0);
    public byte[] Ticket { get; } = new byte[48];
    public string Code => "ARC2." + Convert.ToBase64String(Ticket).Replace('+', '-').Replace('/', '_');
    private bool started;

    public async Task StartAsync(byte[] secret)
    {
        if (secret.Length != 48) throw new InvalidDataException("Disable Internet and enable it again to reset this PC’s code.");
        Listener.Server.ExclusiveAddressUse = true;
        Listener.Start(2);
        ushort port = (ushort)((IPEndPoint)Listener.LocalEndpoint).Port;
        var id = new byte[32];
        try
        {
            if (await Task.Run(() => arcsec_host(secret[..32], secret[32..], port, id)) != 0)
                throw new IOException("Could not start iroh. Check the Internet connection and restart sharing.");
            started = true;
            id.CopyTo(Ticket, 0);
            secret.AsSpan(32).CopyTo(Ticket.AsSpan(32));
        }
        catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            throw new IOException("Keep the matching arcsec_net.dll next to Arcsec.exe.", e);
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    // One viewer owns the display. Cancel and drain the other accept before
    // starting a session so it cannot consume the next reconnect.
    public async Task<(TcpListener Source, TcpClient Client)> AcceptAsync(TcpListener? lan, CancellationToken stop)
    {
        if (lan is null) return (Listener, await Listener.AcceptTcpClientAsync(stop));
        using var race = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var local = lan.AcceptTcpClientAsync(race.Token).AsTask();
        var remote = Listener.AcceptTcpClientAsync(race.Token).AsTask();
        var first = await Task.WhenAny(local, remote);
        race.Cancel();
        try { (await (first == local ? remote : local)).Dispose(); }
        catch (OperationCanceledException) when (race.IsCancellationRequested) { }
        return (first == remote ? Listener : lan, await first);
    }

    public async ValueTask DisposeAsync()
    {
        if (started) await Task.Run(arcsec_stop);
        Listener.Stop();
    }
}
