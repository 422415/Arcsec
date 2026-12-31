using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using Arcsec;

internal static class PairedDeviceTests
{
    public static async Task RunAsync(IPAddress local, byte[] pixels)
    {
        using var host = Invitation.CreateDeviceIdentity();
        using var viewer = Invitation.CreateDeviceIdentity();
        using var other = Invitation.CreateDeviceIdentity();
        var hostPin = host.GetCertHash(HashAlgorithmName.SHA256);
        var viewerPin = viewer.GetCertHash(HashAlgorithmName.SHA256);
        byte[]? rememberedHost = null, rememberedViewer = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var listener = Start();
        try
        {
            using var invite = new Invitation(host);
            using var pairing = Pairing.Parse(invite.Code);
            var server = Session.ShareAsync(listener, local, invite, (_, _) => Task.FromResult(true),
                () => new VideoFrame(FrameCodec.Jpeg, pixels), timeout.Token,
                device: new DeviceAccess(host, null, pin => rememberedViewer = pin));
            await ReceiveOneAsync(pairing, new DeviceAccess(viewer, null, pin => rememberedHost = pin));
            await ObserveEnd(server);
            Ensure(rememberedHost?.SequenceEqual(hostPin) == true, "The viewer enrolled the wrong host.");
            Ensure(rememberedViewer?.SequenceEqual(viewerPin) == true, "The host enrolled the wrong viewer.");
        }
        finally { listener.Stop(); }

        listener = Start();
        try
        {
            var oldAddress = local.GetAddressBytes();
            oldAddress[3] = oldAddress[3] == 43 ? (byte)44 : (byte)43;
            for (int attempt = 0; attempt < 2; ++attempt)
            {
                bool auto = attempt == 1;
                int approvals = 0, releases = 0;
                var grant = new InputGrant(_ => throw new Exception("Unexpected test input."), () => releases++);
                // First reconnect after a DHCP change. The wrong certificates
                // must still fail before approval, even on the paired subnet.
                var savedAddress = attempt == 0 ? new IPAddress(oldAddress) : local;
                var server = Session.ShareAsync(listener, savedAddress, null, (peer, _) => {
                    Ensure(peer.Equals(local), "Approval must show the viewer's actual address.");
                    approvals++;
                    if (auto) grant.Allow();
                    return Task.FromResult(true);
                }, () => new VideoFrame(FrameCodec.Jpeg, pixels), timeout.Token, grant: grant,
                    device: new DeviceAccess(host, rememberedViewer), internetTicket: RandomNumberGenerator.GetBytes(48),
                    savedLanPrefix: 24);
                if (attempt == 0)
                {
                    await RejectAsync(null);
                    await RejectAsync(new DeviceAccess(other, rememberedHost));
                    await RejectAsync(new DeviceAccess(viewer, other.GetCertHash(HashAlgorithmName.SHA256)));
                    Ensure(approvals == 0, "An unverified device reached the approval step.");
                }
                await ReceiveOneAsync(null, new DeviceAccess(viewer, rememberedHost),
                    permission => Ensure((permission != 0) == auto, "The grant did not match the approval policy."));
                await ObserveEnd(server);
                grant.Revoke();
                Ensure(approvals == 1 && releases == (auto ? 1 : 0), "Unexpected approval or release count.");
            }
        }
        finally { listener.Stop(); }
        Console.WriteLine("PASS one-time enrollment, mutual pinning across a DHCP change, and repeat code-free sessions");

        using (var lan = Start())
        using (var phone = new TcpClient())
        {
            var otherSubnet = local.GetAddressBytes();
            otherSubnet[2] ^= 1;
            await phone.ConnectAsync((IPEndPoint)lan.LocalEndpoint, timeout.Token);
            using var accepted = await lan.AcceptTcpClientAsync(timeout.Token);
            bool blocked = false;
            await Session.ShareAsync(lan, new IPAddress(otherSubnet), null,
                (_, _) => throw new Exception("Unexpected approval from outside the paired subnet."),
                () => null, timeout.Token, text => blocked = text.StartsWith("Blocked connection"),
                device: new DeviceAccess(host, rememberedViewer), acceptedClient: accepted, savedLanPrefix: 24);
            Ensure(blocked, "A saved viewer address change must stay on the paired subnet.");
        }

        using (var lan = Start())
        using (var phone = new TcpClient())
        {
            var ticket = RandomNumberGenerator.GetBytes(48);
            await phone.ConnectAsync((IPEndPoint)lan.LocalEndpoint, timeout.Token);
            using var accepted = await lan.AcceptTcpClientAsync(timeout.Token);
            bool limits = false, hevc = false;
            var serve = Session.ShareAsync(lan, local, null, (_, _) => Task.FromResult(true),
                () => {
                    Ensure(limits && hevc, "Captured a default picture before the saved phone chose its codec.");
                    return new VideoFrame(FrameCodec.Hevc420, pixels);
                }, timeout.Token,
                device: new DeviceAccess(host, rememberedViewer), acceptedClient: accepted, internetTicket: ticket,
                setAndroidVideo: (h60, h120, _, _) => limits = h60 == 2160 && h120 == 2160,
                setHevc420: enabled => hevc = enabled);
            using (var tls = new SslStream(phone.GetStream(), false, (_, cert, _, _) =>
                cert?.GetCertHash(HashAlgorithmName.SHA256).SequenceEqual(hostPin) == true))
            {
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions {
                    TargetHost = local.ToString(), AllowTlsResume = false, ApplicationProtocols = [new("arcsec-saved/1")],
                    ClientCertificates = new() { viewer }, LocalCertificateSelectionCallback = (_, _, _, _, _) => viewer
                }, timeout.Token);
                await tls.WriteAsync("LNS4"u8.ToArray(), timeout.Token);
                var setup = new byte[49];
                await tls.ReadExactlyAsync(setup, timeout.Token);
                Ensure(setup[0] == 1 && setup.AsSpan(1).SequenceEqual(ticket), "Incorrect saved route response.");
                // Leave enough time for a default 60 Hz capture to race the selection.
                await Task.Delay(60, timeout.Token);
                var selection = new byte[2 * RemoteInput.WireSize];
                new RemoteInput(InputKind.AndroidVideo, 2160, 2160).Write(selection, 0);
                new RemoteInput(InputKind.AcceptHevc420).Write(selection.AsSpan(RemoteInput.WireSize), 0);
                await tls.WriteAsync(selection, timeout.Token);
                await tls.ReadExactlyAsync(new byte[12 + pixels.Length], timeout.Token);
            }
            await ObserveEnd(serve);
        }
        Console.WriteLine("PASS approved LAN viewer receives the saved route, legacy clients retain original framing");

        using (var relay = new TcpListener(IPAddress.Loopback, 0))
        {
            relay.Start();
            using var invite = new Invitation(host);
            var device = new DeviceAccess(host, rememberedViewer);
            int approvals = 0, virtualRequests = 0;
            Task Serve(Invitation? invitation) => Session.ShareAsync(relay, local, invitation, (_, _) => {
                approvals++;
                return Task.FromResult(false);
            }, () => throw new Exception("Unexpected capture"), timeout.Token, device: device, internet: true,
                approveVirtualScreen: (_, _) => {
                    virtualRequests++;
                    return Task.FromResult(false);
                });
            try { await Serve(invite); throw new Exception("Internet mode allowed invitation enrollment."); }
            catch (InvalidOperationException e) when (e.Message.Contains("previously paired")) { }

            var server = Serve(null);
            foreach (var version in new[] { "LNS4", "LNI1", "LNI2", "LNI3", "VNI3" })
            {
                if (version is "LNI2" or "LNI3" or "VNI3") server = Serve(null);
                int before = approvals;
                using var tcp = new TcpClient();
                await tcp.ConnectAsync((IPEndPoint)relay.LocalEndpoint, timeout.Token);
                using var tls = new SslStream(tcp.GetStream(), false, (_, cert, _, _) =>
                    cert?.GetCertHash(HashAlgorithmName.SHA256).SequenceEqual(hostPin) == true);
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions {
                    TargetHost = "localhost", EnabledSslProtocols = SslProtocols.Tls13, AllowTlsResume = false,
                    ClientCertificates = new() { viewer }, LocalCertificateSelectionCallback = (_, _, _, _, _) => viewer
                }, timeout.Token);
                await tls.WriteAsync(System.Text.Encoding.ASCII.GetBytes(version), timeout.Token);
                var answer = new byte[1];
                int n = await tls.ReadAsync(answer, timeout.Token);
                Ensure(version != "LNS4" ? n == 1 && answer[0] == 0 && approvals == before + (version == "VNI3" ? 0 : 1)
                    : n == 0 && approvals == 0,
                    "Internet mode accepted a LAN request or skipped the host decision.");
                if (version != "LNS4") await ObserveEnd(server);
            }
            Ensure(virtualRequests == 1, "The saved virtual screen request requires its own decision.");
        }
        Console.WriteLine("PASS saved Internet access requires an existing pairing and an explicit Internet request");

        foreach (string version in new[] { "LNV1", "LNV3" })
        {
            using var relay = new TcpListener(IPAddress.Loopback, 0);
            relay.Start();
            using var invite = Invitation.CreateInternet();
            using var code = Pairing.Parse(invite.Code);
            int approvals = 0;
            Task Serve(InputGrant? grant = null) => Session.ShareAsync(relay, null, invite, (_, _) => {
                approvals++;
                return Task.FromResult(false);
            }, () => throw new Exception("Unexpected capture"), timeout.Token, grant: grant, internet: true);
            try { await Serve(new InputGrant(_ => { }, () => { })); throw new Exception("Allowed Internet invitation control."); }
            catch (InvalidOperationException e) when (e.Message.Contains("view-only")) { }
            var server = Serve();
            foreach (var (header, correct) in new[] { ("LNS3", true), (version, false), (version, true) })
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync((IPEndPoint)relay.LocalEndpoint, timeout.Token);
                using var tls = new SslStream(tcp.GetStream(), false, (_, cert, _, _) =>
                    cert?.GetCertHash(HashAlgorithmName.SHA256).SequenceEqual(code.Fingerprint) == true);
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions {
                    TargetHost = "localhost", EnabledSslProtocols = SslProtocols.Tls13
                }, timeout.Token);
                var hello = System.Text.Encoding.ASCII.GetBytes(header).Concat(code.Token).ToArray();
                if (!correct) hello[4] ^= 1;
                await tls.WriteAsync(hello, timeout.Token);
                var answer = new byte[1];
                int n = await tls.ReadAsync(answer, timeout.Token);
                Ensure(header == version && correct ? n == 1 && answer[0] == 0 && approvals == 1 : n == 0 && approvals == 0,
                    "Only an Internet hello with the invitation token may request viewing.");
            }
            await ObserveEnd(server);
            Ensure(!invite.TryConsume(code.Token) && !invite.TryConsume(new byte[16]), "Invitation replayed after use.");
        }
        Console.WriteLine("PASS view-only Internet invitations verify a one-use token for relay and direct video");

        Ensure(!NearbyPairing.SameNetwork(IPAddress.Parse("192.168.1.20"), IPAddress.Parse("192.168.2.20"), 24),
            "Nearby pairing crossed a subnet.");
        foreach (bool match in new[] { false, true })
        {
            listener = Start();
            try
            {
                rememberedHost = rememberedViewer = null;
                using var invite = new Invitation(host);
                using var end = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                var number = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                bool approved = false, received = false;
                var server = Session.ShareAsync(listener, null, invite,
                    (_, _) => Task.FromResult(approved = true),
                    () => new VideoFrame(FrameCodec.Jpeg, pixels), timeout.Token,
                    device: new DeviceAccess(host, null, pin => rememberedViewer = pin),
                    nearby: new NearbyPairing(32, (_, value, _) => {
                        number.SetResult(value);
                        return Task.FromResult(true);
                    }));
                var client = Session.ViewAsync(local, null, () => { }, _ => {
                    received = true;
                    end.Cancel();
                    return ValueTask.CompletedTask;
                }, end.Token, device: new DeviceAccess(viewer, null, pin => rememberedHost = pin),
                    nearby: new NearbyPairing(32, async (_, value, token) => {
                        Ensure(await number.Task.WaitAsync(token) == value, "The two pairing numbers differ.");
                        Ensure(!approved && rememberedViewer is null, "Access granted before both users confirmed.");
                        return match;
                    }));
                if (!match)
                {
                    foreach (var side in new[] { client, server })
                        try { await side; }
                        catch (InvalidOperationException error) when (error.Message.StartsWith("Pairing cancelled")) { }
                    Ensure(!approved && !received && rememberedHost is null && rememberedViewer is null,
                        "Declined pairing saved a pin or shared a frame.");
                }
                else
                {
                    await ObserveEnd(client);
                    await ObserveEnd(server);
                    Ensure(approved && received && rememberedHost?.SequenceEqual(hostPin) == true &&
                        rememberedViewer?.SequenceEqual(viewerPin) == true, "Nearby pairing failed.");
                }
            }
            finally { listener.Stop(); }
        }
        Console.WriteLine("PASS nearby number comparison, decline and verified certificate enrollment");

        TcpListener Start()
        {
            var opened = new TcpListener(local, Session.Port);
            opened.Start();
            return opened;
        }

        async Task ReceiveOneAsync(Pairing? pairing, DeviceAccess device, Action<ulong>? checkPermission = null)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            ulong permission = 0;
            bool gotFrame = false;
            var task = Session.ViewAsync(local, pairing, () => { }, _ => {
                gotFrame = true;
                checkPermission?.Invoke(permission);
                stop.Cancel();
                return ValueTask.CompletedTask;
            }, stop.Token, permissionsChanged: value => permission = value, device: device);
            await ObserveEnd(task);
            Ensure(gotFrame, "The paired connection returned without a frame.");
        }

        async Task RejectAsync(DeviceAccess? device)
        {
            try
            {
                using var invite = device is null ? new Invitation(host) : null;
                using var pairing = invite is null ? null : Pairing.Parse(invite.Code);
                await Session.ViewAsync(local, pairing, () => throw new Exception("Unverified viewer approved."),
                    _ => throw new Exception("Unverified viewer received a frame."), timeout.Token, device: device);
            }
            catch (Exception error) when (error is AuthenticationException or IOException) { return; }
            throw new Exception("Expected an unverified connection to be rejected.");
        }
    }

    private static async Task ObserveEnd(Task task)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (Exception error) when (error is OperationCanceledException or IOException) { }
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
