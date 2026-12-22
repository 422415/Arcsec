using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Arcsec;

internal static class Program
{
    const string MotionHash = "511F75FE06A304AD41E793F87D7EE78ED2E40F80E77A4D47973F2775CA5FD829";
    static readonly TimeSpan RoundLimit = TimeSpan.FromMinutes(16);
    static string runDir = ".";

    [DllImport("kernel32.dll")]
    static extern uint SetThreadExecutionState(uint flags);

    [STAThread]
    static void Main(string[] args)
    {
        bool local = args is ["--loopback"];
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);
#if DRIVE_REPLAY
        if (args is ["--drive-check"])
        {
            try { DriveReplay.CheckAsync().GetAwaiter().GetResult(); }
            catch (Exception e) { Console.Error.WriteLine(e); Environment.ExitCode = 1; }
            return;
        }
#endif
        if (args is ["--motion-round",var value] && int.TryParse(value,out int port) && port is >1023 and <=65535)
        {
            try
            {
                using var dll = File.OpenRead("ArcsecGpu.dll");
                if (Convert.ToHexString(SHA256.HashData(dll)) != MotionHash) return;
                ApplicationConfiguration.Initialize();
                using var video = new TcpListener(IPAddress.Loopback,port);
                video.Start();
                using var invitation = Invitation.CreateInternet();
                Console.WriteLine(invitation.Code);
                Console.Out.Flush();
                Share(video,invitation,CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (Exception e) { TraceEvent("Video closed "+e.GetType().Name); }
#if DRIVE_REPLAY
            finally { DriveReplay.Current.Record(); }
#endif
            return;
        }
        if (args is ["--station"] or ["--station-check"] || (args.Length == 0 && !File.Exists("one-session.request") && File.Exists("arcsec_lab.dll")))
        {
            ApplicationConfiguration.Initialize();
            using var dll = File.OpenRead("ArcsecGpu.dll");
            if (Convert.ToHexString(SHA256.HashData(dll)) != MotionHash) throw new InvalidDataException("Wrong motion source");
            using var station = new LabStation(args is ["--station-check"]);
            Application.Run(station);
            return;
        }
        // The public build supports paired stations and loopback checks only.
        if (!local) return;
        string result = "Finished";
        try
        {
            if (!local) File.Move("one-session.request", "one-session.started");
            using (var dll = File.OpenRead("ArcsecGpu.dll"))
            {
                if (Convert.ToHexString(SHA256.HashData(dll)) != MotionHash)
                    throw new InvalidDataException("Wrong motion source");
                ApplicationConfiguration.Initialize();
                SetThreadExecutionState(0x80000001); // System awake only, no display or lock policy changes.
                Run(local).GetAwaiter().GetResult();
            }
        }
        catch (OperationCanceledException) { result = "Time limit or idle timeout"; }
        catch (Exception e) { result = e.GetType().Name; }
        finally
        {
            SetThreadExecutionState(0x80000000);
            File.Delete("ready.txt");
            File.WriteAllText("end.txt", $"{DateTimeOffset.Now:O} {result}");
        }
    }

    internal static X509Certificate2 NightCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Arcsec Overnight", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, true));
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.UserKeySet);
    }

    internal static async Task Run(bool local, LabStation? station=null)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(station?.Stop ?? CancellationToken.None);
        if (station == null) lifetime.CancelAfter(TimeSpan.FromMinutes(535));
        var stop = lifetime.Token;
        using var cert = station == null ? NightCertificate() : null;
        var leaf = station?.Certificate ?? cert!;
        var credentials = SslStreamCertificateContext.Create(leaf, null, offline:true);
        var code = station?.Code.ToArray() ?? LabStation.MakeCode(leaf);
        byte[]? phone = null;
        var loopback = station?.Address ?? LabStation.Reserve();
        using var listener = new TcpListener(loopback);
        listener.Start();
        InternetRelay? relay = local ? null : new();
        InternetRelay? previous = null;
        var started = Stopwatch.StartNew();
        try
        {
            var address = relay is null ? loopback : await relay.StartAsync(listener,stop);
            var until = DateTimeOffset.Now.AddMinutes(30);
            if (station == null)
            {
                Directory.CreateDirectory("reports");
                File.WriteAllText("ready.tmp", $"{address}#{Convert.ToBase64String(code).Replace('+','-').Replace('/','_')}\nStart by {until:O}");
                File.Move("ready.tmp","ready.txt",true);
            }
            var idle = until;
            int count = 0;
            bool cooling = false;
            var trials = new Trials();
            while (true)
            {
                var left = station != null && phone == null ? TimeSpan.FromDays(1) : idle - DateTimeOffset.Now;
                if (left <= TimeSpan.Zero) return;
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(stop);
                wait.CancelAfter(left);
                using var player=new Process();
                bool launched=false;
                using (var client=await listener.AcceptTcpClientAsync(wait.Token))
                using (var tls = new SslStream(client.GetStream()))
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(wait.Token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(10));
                    var ct = timeout.Token;
                    try
                    {
                        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions {
                            ServerCertificateContext = credentials, EnabledSslProtocols = SslProtocols.Tls13,
                            AllowRenegotiation = false, AllowTlsResume = false
                        }, ct);
                        // One phone claims this test. Only versioned clients can request a
                        // locally staged renderer at a report boundary.
                        var head = new byte[41];
                        await tls.ReadExactlyAsync(head,ct);
                        if (!CryptographicOperations.FixedTimeEquals(head.AsSpan(0,16),code.AsSpan(0,16))) continue;
                        int round = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(32));
                        int size = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(37));
                        bool feedback = (head[36] & 128) != 0;
                        head[36] &= 127;
                        if (round is < 0 or > 300 || head[36] > 2 || size is < 0 or > 65536) continue;
                        if (phone != null && !CryptographicOperations.FixedTimeEquals(head.AsSpan(16,16),phone))
                        {
                            // A fresh Start from the paired phone after an app exit can
                            // replace an abandoned claim only between video workers.
                            if (station==null || round!=0 || size!=0 || head[36]!=1) continue;
                            File.WriteAllText(Path.Combine(runDir,"end.txt"),$"{DateTimeOffset.Now:O} Restarted on phone");
                            phone=null;
                            count=0;
                            trials=new Trials();
                            cooling=false;
                        }
                        if (station != null && (phone == null && (head[36] != 1 || size != 0 || round != 0)
                            || round != count && round != count-1)) continue;
                        var report = new byte[size];
                        await tls.ReadExactlyAsync(report,ct);
                        if (phone == null)
                        {
                            phone = head[16..32];
                            if (station == null) File.Delete("ready.txt");
                            else runDir = station.Begin();
                            lifetime.CancelAfter(TimeSpan.FromMinutes(482));
                        }
                        // A lost launch reply leaves an unused invitation until the worker
                        // exits. A retry from this claim can then replace just that launch.
                        if (station != null && round == count-1) count--;
                        var fileName = Path.Combine(runDir,$"reports/{round:D3}.txt");
                        if (size != 0 && !File.Exists(fileName))
                        {
                            File.WriteAllBytes(fileName+".tmp", report);
                            File.Move(fileName+".tmp",fileName);
                        }
                        async Task Notice(string text)
                        {
                            if (feedback) await tls.WriteAsync(Encoding.ASCII.GetBytes(text+"\n"),ct);
                        }
                        if (size != 0) await Notice($"SAVED {round}");
                        if (head[36] == 0 || count >= 300)
                        {
                            await tls.WriteAsync("DONE\n"u8.ToArray(),ct);
                            return;
                        }
                        timeout.CancelAfter(TimeSpan.FromSeconds(40));
                        var exe=Environment.ProcessPath!;
                        var marker=Path.Combine(runDir,"next-build.txt");
                        if (File.Exists(marker) &&
                            int.TryParse(File.ReadAllText(marker),out var release) && release is >=66 and <=999)
                        {
                            var next=Path.GetFullPath(Path.Combine(runDir,$"build-{release}/ArcsecNight.exe"));
                            if (File.Exists(next)) exe=next;
                        }
                        string version=FileVersionInfo.GetVersionInfo(exe).ProductVersion!;
                        // Choose before issuing the next 30-second invitation. Built-in
                        // trials can only select settings already compiled into the Lab.
                        bool bundled = report.AsSpan().StartsWith("Arcsec-Profile="u8);
                        string prefix = bundled ? "Arcsec-Profile=" : "Arcsec-Renderer=";
                        int firstLine = Array.IndexOf(report,(byte)'\n');
                        if (head[36] == 1 && round > 0 && round==count && firstLine > prefix.Length && firstLine <= prefix.Length+4 &&
                            (bundled || report.AsSpan().StartsWith("Arcsec-Renderer="u8)) &&
                            int.TryParse(Encoding.ASCII.GetString(report,prefix.Length,firstLine-prefix.Length), out int installed) &&
                            installed >= 519)
                        {
                            string last=File.ReadAllText(Path.Combine(runDir,$"reports/{round:D3}.host"));
                            string choice=Path.Combine(runDir,$"profile-{round:D3}.txt");
                            string sample=Encoding.UTF8.GetString(report);
                            int currentRenderer=0;
                            if (station!=null && bundled && feedback)
                            {
                                // Only the controller can opt in, immediately after the profile header.
                                string second=sample.Split('\n',3)[1];
                                if (second.StartsWith("Arcsec-Renderer=",StringComparison.Ordinal))
                                    int.TryParse(second.AsSpan("Arcsec-Renderer=".Length),out currentRenderer);
                            }
                            string update=Path.Combine(runDir,$"update-{round:D3}.txt");
                            if (bundled && last!=version)
                            {
                                await Notice("WHY Hold profile to measure the Windows change separately.");
                            }
                            else if (currentRenderer>=590 && File.Exists(update))
                            {
                                // A reviewed offer belongs to one paired session, round and source version.
                                var offer=File.ReadAllLines(update);
                                if (offer.Length==3 && offer[0]==currentRenderer.ToString() &&
                                    int.TryParse(offer[1],out int target) && target>currentRenderer && target<=9999)
                                {
                                    var file=new FileInfo(Path.Combine(runDir,$"renderer-{target}.apk"));
                                    if (file.Exists && file.Length is >0 and <=2097152)
                                    {
                                        var bytes=File.ReadAllBytes(file.FullName);
                                        await Notice("WHY "+offer[2]);
                                        await Notice($"UPDATE {target} {bytes.Length}");
                                        await tls.WriteAsync(bytes,ct);
                                        TraceEvent($"Offered renderer {target} after round {round}. {offer[2]}");
                                        continue;
                                    }
                                }
                                await Notice("WHY Renderer offer no longer matches. Keep the current settings.");
                            }
                            else if (bundled && feedback && File.Exists(choice))
                            {
                                var selected=File.ReadAllLines(choice);
                                if (selected.Length!=2 || !int.TryParse(selected[0],out int profile) ||
                                    profile is not (520 or 530 or 540 or 550 or 560 or 570)) throw new InvalidDataException();
                                await Notice("WHY "+selected[1]);
                                if (profile!=installed)
                                {
                                    TraceEvent($"Selected profile {profile} after round {round}. {selected[1]}");
                                    await tls.WriteAsync(Encoding.ASCII.GetBytes($"PROFILE {profile}\n"),ct);
                                    continue;
                                }
                            }
                            else if (bundled || station==null)
                            {
                                int renderer = !bundled && File.Exists("next-renderer.txt") &&
                                    int.TryParse(File.ReadAllText("next-renderer.txt"),out var staged)
                                    ? staged : trials.Next(round,installed,sample,TraceEvent,bundled,last+"/"+currentRenderer);
                                if (bundled) await Notice("WHY "+trials.Reason);
                                if (bundled && renderer > installed)
                                {
                                    await tls.WriteAsync(Encoding.ASCII.GetBytes($"PROFILE {renderer}\n"),ct);
                                    continue;
                                }
                                var file = new FileInfo($"renderer-{renderer}.apk");
                                if (!bundled && renderer > installed && renderer <= 9999 && file.Exists && file.Length is >0 and <=2097152)
                                {
                                    var bytes=File.ReadAllBytes(file.FullName);
                                    await tls.WriteAsync(Encoding.ASCII.GetBytes($"UPDATE {renderer} {bytes.Length}\n"),ct);
                                    await tls.WriteAsync(bytes,ct);
                                    TraceEvent($"Offered renderer {renderer} after round {round}");
                                    continue;
                                }
                            }
                        }
                        // Return the next endpoint over the pinned connection while the old
                        // forward is still live. A lost reply can be retried on either one.
                        if (relay != null && started.Elapsed >= TimeSpan.FromMinutes(30))
                        {
                            var fresh = new InternetRelay();
                            try { address = await fresh.StartAsync(listener,ct); }
                            catch (Exception e) when (!stop.IsCancellationRequested)
                            {
                                await fresh.DisposeAsync();
                                TraceEvent("Relay renewal " + e.GetType().Name);
                                await tls.WriteAsync("RETRY\n"u8.ToArray(),ct);
                                continue;
                            }
                            if (previous != null) await previous.DisposeAsync();
                            previous = relay;
                            relay = fresh;
                            started.Restart();
                            TraceEvent("Relay renewed");
                        }
                        if (head[36] == 2)
                        {
                            // Keep the claimed session and rotate its relay even when no
                            // motion worker is running. Never extend the session lifetime.
                            if (!cooling) TraceEvent($"Cooling after round {round}");
                            cooling = true;
                            idle = DateTimeOffset.Now.AddMinutes(10);
                            await tls.WriteAsync(Encoding.ASCII.GetBytes($"COOL {address}\n"),ct);
                            continue;
                        }
                        if (cooling) TraceEvent($"Cooling ended after round {round}");
                        cooling = false;
                        // Only the local operator selects a version. An update is installed
                        // in a new directory and activated atomically between rounds.
                        player.StartInfo=new ProcessStartInfo(exe) {
                            UseShellExecute=false, CreateNoWindow=true, RedirectStandardOutput=true,
                            WorkingDirectory=Path.GetDirectoryName(exe)!,
                            ArgumentList={ "--motion-round",loopback.Port.ToString() }
                        };
                        listener.Stop();
                        launched=player.Start();
                        var key=await player.StandardOutput.ReadLineAsync(ct);
                        if (key==null || key.Length!=64)throw new IOException("Motion host could not start");
                        File.WriteAllText(Path.Combine(runDir,$"reports/{round+1:D3}.host"),version);
                        TraceEvent($"Round {round+1} host {version}");
                        string changeFile = Path.Combine(Path.GetDirectoryName(exe)!,"change.txt");
                        string change = File.Exists(changeFile) ? File.ReadAllText(changeFile).Trim() :
                            round>0 && File.Exists(marker) ? "Restored the original Windows build for this test." :
                            "Saved PC trials support optional signed Android renderer updates between rounds.";
                        await Notice("HOST "+version+" "+change.Replace('\n',' ').Replace('\r',' '));
                        await tls.WriteAsync(Encoding.ASCII.GetBytes($"{address}#{key}\n"),ct);
                    }
                    catch (Exception e) when (e is AuthenticationException or IOException or OperationCanceledException or SocketException)
                    {
                        if (launched && !player.HasExited)player.Kill();
                        launched=false;
                        if (stop.IsCancellationRequested)return;
                    }
                }
                if (!launched){listener.Start();continue;}
                count++;
                // Keep the report retry window even after a lost stream.
                var roundDeadline = DateTimeOffset.Now + RoundLimit;
                try { await player.WaitForExitAsync(stop); }
                finally { if(!player.HasExited)player.Kill(); }
                stop.ThrowIfCancellationRequested();
                listener.Start();
                var exited = DateTimeOffset.Now;
                idle = (station != null || exited > roundDeadline ? exited : roundDeadline).AddMinutes(10);
                TraceEvent($"Worker {count} exited {player.ExitCode}. Waiting for phone until {idle:O}");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(code);
            if (relay != null) await relay.DisposeAsync();
            if (previous != null) await previous.DisposeAsync();
        }
    }

    static void TraceEvent(string message) =>
        File.AppendAllText(Path.Combine(runDir,"night.log"),$"{DateTimeOffset.Now:O} {message}\n");

    static async Task Share(TcpListener listener,Invitation invite,CancellationToken stop)
    {
        using var run = CancellationTokenSource.CreateLinkedTokenSource(stop);
        run.CancelAfter(TimeSpan.FromSeconds(30));
        var profile = VideoProfile.Choices.Single(p => p.UseGpu && !p.Hevc444 && p.FramesPerSecond == 60);
        using var capture = new HostVideo(profile, true, _=>{}, run.Token, Screen.PrimaryScreen!.DeviceName, internet:true);
        using var pacing = FramePacingTimer.TryCreate();
        await Session.ShareAsync(listener,null,invite,(_,_) => {
            run.CancelAfter(RoundLimit);
            TraceEvent("Motion connected");
            return Task.FromResult(true);
        },capture.Capture,run.Token,framesPerSecond:60,requestJpeg:capture.RequestJpeg,
            frameRate:capture.FrameRate,videoDelivery:capture.Observe,
            waitForFrame:pacing is null ? null : pacing.WaitAsync,
            waitForSource:_ => new(capture.WaitForSource()),setHevc420:capture.SetHevc420,
            confirmUnchanged:capture.ConfirmUnchanged,stillText:capture.StillText,internet:true,
            requestKeyFrame:capture.RequestKeyFrame,stageLatest:capture.StageLatest
#if !BEFORE_REFRESH_TRIAL
            ,trialShortRefresh:true
#endif
            );
    }
}
