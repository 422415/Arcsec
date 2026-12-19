using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace LanShare;

// A temporary transport for the paired-only TLS listener. There is never a
// forward to the LAN listener, a configurable target or a user SSH identity.
internal sealed class InternetRelay : IAsyncDisposable
{
    private const string Service = "free.pinggy.io";
    // Published at https://pinggy.io/ (SSH host key fingerprint).
    private const string HostKey = "nFd5rfJMGuZXvfeRzJ/BtT3TfksAxTWMajcrHRcI7AM";
    private readonly CancellationTokenSource ended = new(TimeSpan.FromMinutes(60));
    private SshClient? client;
    private ForwardedPortRemote? port;
    private ShellStream? announcements;
    public CancellationToken Ended => ended.Token;

    public async Task<IPEndPoint> StartAsync(TcpListener listener, CancellationToken cancel)
    {
        if (listener.LocalEndpoint is not IPEndPoint local || !local.Address.Equals(IPAddress.Loopback))
            throw new InvalidOperationException("Internet mode needs a dedicated loopback listener.");
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancel, Ended);
        startup.CancelAfter(TimeSpan.FromSeconds(20));
        var token = startup.Token;
        var service = (await Dns.GetHostAddressesAsync(Service, AddressFamily.InterNetwork, token)
            .ConfigureAwait(false)).FirstOrDefault() ?? throw new IOException("The Internet relay is unavailable.");
        var ssh = client = new SshClient(service.ToString(), 443, "tcp", "");
        ssh.ConnectionInfo.Timeout = TimeSpan.FromSeconds(7);
        ssh.KeepAliveInterval = TimeSpan.FromSeconds(20);
        ssh.HostKeyReceived += (_, e) => e.CanTrust =
            Convert.ToBase64String(SHA256.HashData(e.HostKey)).TrimEnd('=') == HostKey;
        ssh.ErrorOccurred += RelayFailed;
        await ssh.ConnectAsync(token).ConfigureAwait(false);
        port = new ForwardedPortRemote(IPAddress.Loopback, 0, IPAddress.Loopback, (uint)local.Port);
        ssh.AddForwardedPort(port);
        port.Start();
        // Pinggy announces the external port separately from the SSH channel port.
        // No terminal, interactive commands or relay-provided log text reach the UI.
        announcements = ssh.CreateShellStreamNoTerminal(4096);
        announcements.Closed += RelayFailed;
        for (int i = 0; i < 16; i++)
        {
            token.ThrowIfCancellationRequested();
            var line = announcements.ReadLine(TimeSpan.FromSeconds(5));
            if (line is null) break;
            var match = Regex.Match(line, @"tcp://[a-z0-9.-]+\.pinggy(?:-free)?\.link:([0-9]{1,5})\b",
                RegexOptions.NonBacktracking);
            if (match.Success && ushort.TryParse(match.Groups[1].Value, out ushort number) && number > 1023)
                return new IPEndPoint(service, number);
        }
        throw new IOException("The Internet relay did not return a temporary address.");
    }

    private void RelayFailed(object? sender, EventArgs args) => ended.Cancel();

    public async ValueTask DisposeAsync()
    {
        if (announcements is not null) announcements.Closed -= RelayFailed;
        if (client is not null) client.ErrorOccurred -= RelayFailed;
        await Task.Run(() => {
            try { announcements?.Dispose(); port?.Dispose(); }
            finally { client?.Dispose(); ended.Dispose(); }
        }).ConfigureAwait(false);
    }
}
