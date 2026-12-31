using System.Buffers.Binary;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Arcsec;

[EventSource(Name = "Arcsec-Video")]
internal sealed class VideoTrace : EventSource
{
    internal static readonly VideoTrace Log = new();

    [Event(1)]
    public void FrameReceipt(long frameNumber, double elapsedMilliseconds) =>
        WriteEvent(1, frameNumber, elapsedMilliseconds);
}

public enum FrameCodec { Jpeg, H264, Hevc444, Hevc420 }

public readonly record struct FramePointer(ushort X, ushort Y)
{
    public static ushort Normalize(int coordinate, int size) =>
        (ushort)(Math.Clamp(coordinate, 0, Math.Max(0, size - 1)) * 65535L / Math.Max(1, size - 1));

    public static int ToPixel(ushort coordinate, int size) =>
        (int)((coordinate * (long)Math.Max(0, size - 1) + 32767) / 65535);
}

public readonly record struct VideoFrame(FrameCodec Codec, ReadOnlyMemory<byte> Data, FramePointer? Pointer = null)
{
    // Local receive sequence, shared with presentation receipts. Never sent on the wire.
    public uint Revision { get; init; }
    public uint CaptureEncodeTiming { get; init; }
    public ulong SourceCounts { get; init; }
    public byte WheelTarget { get; init; }
    public double TargetMbps { get; init; }
    // Delivered in the same ordered TLS record sequence as this picture.
    // Empty means discard any previous repairs, including after a restart.
    public ReadOnlyMemory<byte> MixedText { get; init; }
    // Reconstruct this picture from the immediately preceding desktop.
    // It occupies a normal video revision but leaves HEVC references intact.
    public bool Scroll { get; init; }
}

public enum ViewStage { Connecting, Securing, Pairing, Streaming }

public static class Session
{
    public const int Port = 49321;
    public const int MaximumWidth = 1920;
    public const int MaximumHeight = 1080;
    public const int MaximumHevcWidth = 3840;
    public const int MaximumHevcHeight = 2160;
    public const int MaximumFrame = 4 * 1024 * 1024;
    public const int MaximumFramesPerSecond = 120;
    private const uint H264Mask = 0x8000_0000;
    private const uint Hevc444Mask = 0x2000_0000;
    private const uint PointerMask = 0x4000_0000;
    private const uint Unchanged = 0x1000_0000;
    private const uint MixedTextMask = 0x0800_0000;
    private const uint ScrollMask = 0x0400_0000;
    private const uint TimingMask = 0x0200_0000;
    private const uint Hevc420Mask = 0x0100_0000;
    private const uint RelayRepairMask = 0x0080_0000;
    // Negotiated only on the phone video path, which never uses sparse desktop records.
    private const uint PathTimingMask = 0x1000_0000;
    private const uint DeliveryTimingMask = ScrollMask;
    // Android never requests the HEVC 4:4:4 desktop text layer. Its opt-in
    // caret occupies the same four bytes, after the pointer and before timing.
    private const uint CaretMask = MixedTextMask;
    // Android only uses AVC or HEVC 4:2:0. With AcceptActivity the 4:4:4
    // bit announces one extra byte after timing, including on cached copies.
    private const uint ActivityMask = Hevc444Mask;
    public const int MaximumScroll = 64 * 1024;
    public const int MaximumMixedText = 272 * 1024;
    public const int MaximumStillText = 512 * 1024;
    private const int HeaderSize = 12;
    private const int PointerSize = 4;
    private const SslProtocols Protocols = SslProtocols.Tls12 | SslProtocols.Tls13;
    private static ReadOnlySpan<byte> Version => "LNS3"u8;
    private static ReadOnlySpan<byte> DeviceVersion => "LNS4"u8;
    private static ReadOnlySpan<byte> InternetVersion => "LNI1"u8;

    // This accepts only a pre-bound listener so callers explicitly select the local interface.
    public static async Task ShareAsync(
        TcpListener listener, IPAddress? expectedViewer, Invitation? invitation,
        Func<IPAddress, CancellationToken, Task<bool>> approve,
        Func<VideoFrame?> capture, CancellationToken stop, Action<string>? report = null,
        InputGrant? grant = null, int framesPerSecond = 10, Action? requestJpeg = null,
        Func<int>? frameRate = null, Action<VideoDelivery>? videoDelivery = null,
        Func<TimeSpan, CancellationToken, ValueTask>? waitForFrame = null, DeviceAccess? device = null,
        Func<CancellationToken, ValueTask<bool>>? waitForSource = null, Action<bool>? setHevc444 = null,
        Func<bool>? confirmUnchanged = null, Func<Task<ReadOnlyMemory<byte>>>? stillText = null,
        Action? allowLargeHevc444 = null, NearbyPairing? nearby = null, Action<bool>? setHevc420 = null,
        bool internet = false, Action? requestKeyFrame = null, Action? stageLatest = null,
        bool trialShortRefresh = false, Func<FramePointer?>? readCaret = null, TcpClient? acceptedClient = null, byte[]? internetTicket = null,
        Action<int, int, int, int>? setAndroidVideo = null, int savedLanPrefix = 0,
        Func<bool>? skippedIdle = null, Func<ushort, ushort, ushort, ushort>? bindMedia = null,
        Action? submitScrollFrame = null, Action<bool>? setLocalVideo = null,
        Func<IPAddress, CancellationToken, Task<bool>>? approveVirtualScreen = null)
    {
        bool internetInvite = invitation is { IsInternet: true };
        if (internetInvite && (!internet || device is not null || nearby is not null || expectedViewer is not null || grant is not null))
            throw new InvalidOperationException("An Internet invitation is for one view-only connection without enrollment.");
        if (internet && !internetInvite && (invitation is not null || nearby is not null ||
            device is not { PeerFingerprint.Length: 32, RememberPeer: null }))
            throw new InvalidOperationException("Internet access requires a previously paired viewer.");
        if (listener.LocalEndpoint is not IPEndPoint bound ||
            (internet ? !bound.Address.Equals(IPAddress.Loopback) : !LanAddress.IsPrivate(bound.Address))
            || (!internetInvite && (nearby is null ? expectedViewer is null || !LanAddress.IsPrivate(expectedViewer)
                : expectedViewer is not null || invitation is null || nearby.PrefixLength is < 1 or > 32 ||
                    device is not { PeerFingerprint: null, RememberPeer: not null })))
            throw new InvalidOperationException("Sharing requires an explicitly bound private IPv4 address and a private viewer address.");
        using var expired = CancellationTokenSource.CreateLinkedTokenSource(stop);
        if (invitation is not null)
        {
            var remaining = invitation.Expires - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) throw new TimeoutException("The invitation expired.");
            expired.CancelAfter(remaining);
        }
        else if (device?.PeerFingerprint?.Length != 32)
            throw new InvalidOperationException("Pair a viewer before waiting for connections without a code.");

        if (internetTicket is not null && (internet || invitation is not null ||
            device?.PeerFingerprint?.Length != 32 || internetTicket.Length != 48))
            throw new InvalidOperationException("Only a saved LAN viewer can receive an Internet code.");
        var setupProtocol = new SslApplicationProtocol("arcsec-saved/1");
        var mediaProtocol = new SslApplicationProtocol("arcsec-media/1");
        var setupWithSource = new SslApplicationProtocol("arcsec-saved/2");
        var mediaWithSource = new SslApplicationProtocol("arcsec-media/2");
        var setupWithWheel = new SslApplicationProtocol("arcsec-saved/3");
        var mediaWithWheel = new SslApplicationProtocol("arcsec-media/3");
        var credentials = SslStreamCertificateContext.Create(invitation?.Certificate ?? device!.Identity,
            additionalCertificates: null, offline: true);
        RemoteCertificateValidationCallback? validateViewer = device is null ? null
            : (_, certificate, _, _) => MatchesCertificate(certificate, device.PeerFingerprint);
        // A DHCP lease can change on the original LAN. Only a saved, pinned
        // viewer may try mutual TLS from another address on that same subnet.
        bool savedOnLan = !internet && invitation is null &&
            device is { PeerFingerprint.Length: 32, RememberPeer: null } &&
            NearbyPairing.SameNetwork(bound.Address, expectedViewer!, savedLanPrefix);

        do
        {
            using var client = acceptedClient ?? await listener.AcceptTcpClientAsync(expired.Token);
            if (acceptedClient is not null && !bound.Equals(client.Client.LocalEndPoint))
                throw new InvalidOperationException("Connection does not belong to the selected listener.");
            var peer = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
            if (internet ? !peer.Equals(IPAddress.Loopback)
                : nearby is not null ? !NearbyPairing.SameNetwork(bound.Address, peer, nearby.PrefixLength)
                : !peer.Equals(expectedViewer) && !(savedOnLan &&
                    NearbyPairing.SameNetwork(bound.Address, peer, savedLanPrefix)))
            {
                if (nearby is null) report?.Invoke($"Blocked connection from {peer}. Expected viewer at {expectedViewer}.");
                continue;
            }

            client.NoDelay = true;
            // Keep local TCP buffering short so a slow viewer cannot build up much stale video.
            client.SendBufferSize = 64 * 1024;
            using var tls = new SslStream(client.GetStream(), false, validateViewer);
            var secured = false;
            bool directRequested = false, directVideo = false, virtualRequest = false;
            try
            {
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(expired.Token);
                handshake.CancelAfter(TimeSpan.FromSeconds(internet ? 10 : 5));
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions {
                    ServerCertificateContext = credentials, EnabledSslProtocols = internet ? SslProtocols.Tls13 : Protocols,
                    AllowRenegotiation = false, AllowTlsResume = !internet && device is null,
                    ClientCertificateRequired = device is not null,
                    ApplicationProtocols = internetTicket is not null ? [setupWithWheel, setupWithSource, setupProtocol] :
                        internet && bindMedia is not null ? [mediaWithWheel, mediaWithSource, mediaProtocol] : null,
                    CertificateChainPolicy = device is null ? null : PinnedChainPolicy()
                }, handshake.Token);
                if (device is not null && !tls.IsMutuallyAuthenticated)
                    throw new AuthenticationException("The viewer did not prove its device identity.");
                secured = true;

                var hello = new byte[invitation is null || nearby is not null ? 4 : 20];
                try
                {
                    await tls.ReadExactlyAsync(hello, handshake.Token);
                    // Only authenticated, previously paired viewers may ask
                    // for a virtual output. Validate route and version as usual.
                    virtualRequest = invitation is null && hello[0] == (byte)'V';
                    if (virtualRequest) hello[0] = (byte)'L';
                    directVideo = internetInvite ? hello.AsSpan(0, 4).SequenceEqual("LNV3"u8)
                        : internet && hello.AsSpan().SequenceEqual("LNI3"u8);
                    directRequested = directVideo || (internet && !internetInvite && hello.AsSpan().SequenceEqual("LNI2"u8));
                    bool validVersion = directRequested || hello.AsSpan(0, 4).SequenceEqual(
                        internetInvite ? "LNV1"u8 : internet ? InternetVersion :
                        nearby is not null ? NearbyPairing.Version : device is null ? Version : DeviceVersion);
                    if (!validVersion || (nearby is null && invitation is not null && !invitation.TryConsume(hello.AsSpan(4))))
                    {
                        report?.Invoke($"Pairing rejected from {peer}. Check the app version and invitation.");
                        continue;
                    }
                }
                finally { CryptographicOperations.ZeroMemory(hello); }
            }
            catch (Exception error) when (!expired.IsCancellationRequested &&
                error is IOException or AuthenticationException or OperationCanceledException)
            {
                var detail = error.GetBaseException().HResult;
                report?.Invoke(secured
                    ? $"The viewer at {peer} disconnected during pairing. Create a fresh invitation if needed."
                    : $"TLS negotiation with {peer} failed (0x{detail:X8}). Check the viewer's message.");
                continue;
            }

            // A valid request closes the one-use listener even if the host declines.
            if (invitation is not null)
            {
                if (nearby is not null) invitation.Pairing.Dispose();
                listener.Stop();
            }
            using var decision = CancellationTokenSource.CreateLinkedTokenSource(stop);
            if (nearby is not null)
            {
                decision.CancelAfter(TimeSpan.FromSeconds(5));
                string number = await NearbyPairing.ComparisonAsync(tls, decision.Token);
                decision.CancelAfter(TimeSpan.FromSeconds(60));
                if (!await nearby.ConfirmAsync(tls, peer, number, decision.Token))
                    throw new InvalidOperationException("Pairing cancelled. No screen was shared.");
            }
            else decision.CancelAfter(TimeSpan.FromSeconds(30));
            // The relay is local. Display the saved viewer identity only after both pins and the Internet hello.
            var decide = virtualRequest ? approveVirtualScreen : approve;
            var accepted = decide is not null && await decide(internet && !internetInvite ? expectedViewer! : peer, decision.Token);
            if (accepted && invitation is not null && device?.RememberPeer is { } remember)
                remember(tls.RemoteCertificate!.GetCertHash(HashAlgorithmName.SHA256));
            await tls.WriteAsync(new byte[] { accepted ? (byte)1 : (byte)0 }, stop);
            if (!accepted)
                return;
            var protocol = tls.NegotiatedApplicationProtocol;
            bool savedPhone = protocol == setupProtocol || protocol == setupWithSource || protocol == setupWithWheel;
            if (internetTicket is not null && savedPhone)
                await tls.WriteAsync(internetTicket, stop);
            int viewerDrawsPointer = 0;
            bool mediaProtocolEnabled = directVideo && (protocol == mediaProtocol || protocol == mediaWithSource || protocol == mediaWithWheel);
            using var direct = directRequested ? await DirectReceipts.OpenAsync(tls, directVideo, stop,
                detailed: mediaProtocolEnabled) ?? (mediaProtocolEnabled
                    ? await DirectReceipts.OpenIrohAsync(tls, client, bindMedia!, stop) : null) : null;
            // A saved phone can offer a local UDP port while the first TLS
            // pictures are playing. Use the authenticated socket's addresses.
            using var retry = !internet && invitation is null && setAndroidVideo is not null
                ? new DirectRetry((bound.Address, peer))
                : directVideo && direct is null ? new DirectRetry(detailed: mediaProtocolEnabled) : null;
            var receipts = new VideoReceipts(internet, direct?.Video, savedPhone && setAndroidVideo is not null) {
                Retry = retry, RequestKeyFrame = requestKeyFrame, StageLatest = stageLatest, ReadCaret = readCaret,
                TrialShortRefresh = trialShortRefresh,
                SetLocalVideo = internet ? setLocalVideo : null,
                SubmitScrollFrame = submitScrollFrame,
                SkippedIdle = skippedIdle, WheelTiming = protocol == mediaWithWheel || protocol == setupWithWheel,
                SourceTiming = protocol == mediaWithSource || protocol == setupWithSource ||
                    protocol == mediaWithWheel || protocol == setupWithWheel
            };
            async Task Receive(CancellationToken token)
            {
                using var lifetime = direct is not null || retry is not null ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
                void Arrived(uint id) => receipts.Received(id, direct: true);
                var echoes = direct?.ListenAsync(Arrived, lifetime!.Token)
                    ?? retry?.RunAsync(tls, receipts.Attach, Arrived, lifetime!.Token);
                try
                {
                    Task Input(CancellationToken ct) => ReceiveInputAsync(tls, grant, requestJpeg, setHevc444,
                        allowLargeHevc444, receipts, () => Volatile.Write(ref viewerDrawsPointer, 1), ct, setHevc420, setAndroidVideo);
                    if (direct?.Video is not null || retry is not null)
                        await RunDuplexAsync(Input, ct => RunDuplexAsync(
                            p => receipts.ProbeRelayAsync(tls, p), c => receipts.RunCopiesAsync(tls, c), ct), token);
                    else await Input(token);
                }
                finally
                {
                    if (lifetime is not null)
                    {
                        await lifetime.CancelAsync();
                        await echoes!;
                    }
                }
            }
            await RunDuplexAsync(
                token => SendFramesAsync(tls, client.Client, capture, grant, frameRate ?? (() => framesPerSecond),
                    () => Volatile.Read(ref viewerDrawsPointer) != 0, receipts, videoDelivery, waitForFrame, waitForSource, confirmUnchanged, stillText, token),
                Receive, stop);
            return;
        } while (acceptedClient is null);
    }

    internal static async Task RunDuplexAsync(
        Func<CancellationToken, Task> first, Func<CancellationToken, Task> second, CancellationToken stop)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var send = first(lifetime.Token);
        var receive = second(lifetime.Token);
        var finished = await Task.WhenAny(send, receive);
        await lifetime.CancelAsync();
        try { await finished; }
        finally
        {
            try { await (finished == send ? receive : send); }
            catch (Exception error) when (error is OperationCanceledException or IOException or SocketException) { }
        }
    }

    // A count alone can put seconds of old video ahead of a route change.
    // Allow one independent picture to exceed the budget, then wait for credit.
    internal static bool DeliveryBudgetFull(bool direct, double baselineMs, double targetMbps,
        double oldestMs, long outstandingBytes, bool advancing = false)
    {
        double horizon = direct ? Math.Clamp(baselineMs + 100, 140, 220) : Math.Clamp(baselineMs + 40, 90, 180);
        if (advancing) horizon = Math.Min(220, horizon + 60);
        double rate = targetMbps > 0 ? targetMbps : VideoAdaptation.InternetStartupMbps;
        double bytes = Math.Max(12_000, rate * 125 * horizon);
        return oldestMs >= horizon || outstandingBytes >= (direct ? bytes : Math.Min(36_000, bytes));
    }

    internal sealed class VideoReceipts(bool internet, DirectVideo? video, bool savedPhone = false)
    {
        public DirectVideo? Video { get; private set; } = video;
        public DirectRetry? Retry { get; init; }
        public Action? RequestKeyFrame { get; init; }
        public bool TrialShortRefresh { get; init; }
        public Action? StageLatest { get; init; }
        public Action? SubmitScrollFrame { get; init; }
        public Action<bool>? SetLocalVideo { get; init; }
        public Func<FramePointer?>? ReadCaret { get; init; }
        public volatile bool CaretRequested;
        private DirectVideo? suspended;
        private uint resumeAt, firstRelay, relayCache;
        private bool earlyReturn;
        private uint repairAt, lastRepair, hintedRepair;
        private uint refreshFor;
        private long lastRefresh, priorRefresh, oldestRefresh, lastWindowStall, lastBuffered;
        public volatile bool RelayRepairEnabled;
        public volatile bool RelayWindowEnabled;
        public volatile bool RelayRefreshEnabled;
        public readonly TaskCompletionSource PathTiming = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool DeliveryTimingRequested;
        public volatile bool WaitReasonRequested;
        public volatile bool ActivityRequested;
        public bool SourceTiming { get; init; }
        public bool WheelTiming { get; init; }
        public Func<bool>? SkippedIdle { get; init; }
        private long lastIdle;

        public void SuppressedRepeat()
        {
            lock (sync) lastIdle = Stopwatch.GetTimestamp();
        }
        // Only the direct route has two possible TLS writers. UDP sends and
        // receipt processing never wait for the sampler.
        public readonly SemaphoreSlim RelayWriter = new(1, 1);
        public TimeSpan SwitchTime, RoomTime;
        public TimeSpan AckWaitTime, WakeTime, StageTime;
        private TimeSpan copyTime, repairQueueTime, writerWaitTime;
        private long repairQueued;
        private bool returnPending;
        private readonly SemaphoreSlim copyReady = new(0, 1);
        private TaskCompletionSource? copiesDone;

        public async Task ProbeRelayAsync(Stream tls, CancellationToken stop)
        {
            await PathTiming.Task.WaitAsync(stop);
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
            var pulse = new byte[16];
            while (await timer.WaitForNextTickAsync(stop))
            {
                if (!RelayWriter.Wait(0)) continue;
                try
                {
                    uint idleAfter;
                    lock (sync)
                    {
                        if (Video is null || returnPending || resumeAt != 0 || repairAt != 0) continue;
                        // Never carry an old observation across a send or an
                        // encoder/credit stall. Keep the original probe cadence.
                        idleAfter = lastIdle != 0 && Stopwatch.GetElapsedTime(lastIdle).TotalMilliseconds <= 45 ? sent : 0;
                    }
                    BinaryPrimitives.WriteInt32BigEndian(pulse.AsSpan(4), idleAfter == 0 ? -4 : -5);
                    BinaryPrimitives.WriteInt32BigEndian(pulse.AsSpan(8), Environment.TickCount);
                    BinaryPrimitives.WriteUInt32BigEndian(pulse.AsSpan(12), idleAfter);
                    await tls.WriteAsync(pulse.AsMemory(0, idleAfter == 0 ? 12 : 16), stop);
                }
                finally { RelayWriter.Release(); }
            }
        }
        private bool allowParity;

        public void EnableParity()
        {
            lock (sync)
            {
                allowParity = true;
                if ((Video ?? suspended) is { } path) path.ForwardErrorCorrection = true;
            }
        }

        public void EnablePathTiming()
        {
            lock (sync)
            {
                if ((Video ?? suspended) is { } path) path.PathTiming = true;
                else if (Retry is null) return;
                PathTiming.TrySetResult();
            }
        }

        public void Attach(DirectVideo path)
        {
            lock (sync)
            {
                path.ForwardErrorCorrection = allowParity;
                path.PathTiming = PathTiming.Task.IsCompletedSuccessfully;
                if (RelayRepairEnabled) EnableHints(path);
                suspended = path;
                firstRelay = 1;
            }
        }

        private void EnableHints(DirectVideo path)
        {
            path.RelayHint = HintRepair;
            path.RecoveryHint = RecoveryProgress;
            path.RepeatedArrival = RepeatAfterSilence;
            path.ReturnHint = RequestEarlyReturn;
        }

        // Only the authenticated arrival packet repeats during a quiet read.
        // A decoder receipt or TLS copy of the same number is not this hint.
        private void RepeatAfterSilence(uint id)
        {
            lock (sync)
            {
                if (id != received || Video is null || resumeAt != 0 || progressAt == 0 ||
                    !CanRefresh || currentCodec != FrameCodec.Hevc420 || Pending < 5) return;
                double silence = Stopwatch.GetElapsedTime(progressAt).TotalMilliseconds;
                if (silence < 80) return;
                // The last repeat can outlive the first recovery picture. Race
                // one paced repair without advancing ACKs or creating a new IDR.
                if (id == stallProbeThrough && stallKeyPicture != 0 && silence >= 340 &&
                    Stopwatch.GetElapsedTime(timestamps[stallKeyPicture % History]).TotalMilliseconds >= 80)
                {
                    Video.ReplayStallKey(stallKeyPicture);
                    stallKeyPicture = 0;
                }
                if (id <= repeatThrough) return;
                repeatThrough = id;
                WakeSender(RoomExit.Refresh);
            }
        }

        // A signed request can wake a full relay window before the first
        // relay frame arrives. Bind it to this detour and reserve just one
        // refresh slot. No receipt or control permission is inferred.
        private void RequestEarlyReturn(uint boundary)
        {
            lock (sync)
            {
                if (suspended is null || suspended.SuspendedAfter != boundary || resumeAt != 0 ||
                    !CanRefresh || currentCodec != FrameCodec.Hevc420 || sent - received >= DirectVideo.Window) return;
                earlyReturn = true;
                resumeAt = boundary;
                WakeSender(RoomExit.Route);
            }
        }

        // Count every forced restart against the Lab's shorter request spacing.
        // Route changes still take precedence over optional direct refreshes.
        private void MarkRefresh()
        {
            oldestRefresh = priorRefresh;
            priorRefresh = lastRefresh;
            lastRefresh = Stopwatch.GetTimestamp();
        }

        private void RecoveryProgress(uint id, bool refresh)
        {
            lock (sync)
            {
                if (!RelayWindowEnabled || Video is null || resumeAt != 0 || id <= received || id > sent) return;
                if (refresh)
                {
                    if (RequestKeyFrame is null || currentCodec is not (FrameCodec.H264 or FrameCodec.Hevc420) ||
                        refreshFor != 0) return;
                    double since = lastRefresh == 0 ? double.PositiveInfinity : Stopwatch.GetElapsedTime(lastRefresh).TotalMilliseconds;
                    if (TrialShortRefresh && currentCodec == FrameCodec.Hevc420)
                    {
                        // The phone also waits one RTT plus 80 ms, capped at 160 ms.
                        if (since < 80 || (oldestRefresh != 0 && Stopwatch.GetElapsedTime(oldestRefresh).TotalSeconds < 2) ||
                            !Video.NeedsRefresh(id)) return;
                    }
                    else if (!Video.NeedsRefresh(id, since)) return;
                    refreshFor = id;
                }
                else lastBuffered = Stopwatch.GetTimestamp();
                WakeSender(refresh ? RoomExit.Refresh : RoomExit.Buffered);
            }
        }

        public void RefreshIfBlocked(bool motionStalled = false, uint previousReceipt = 0, double drainWaitMs = 0)
        {
            if (RequestKeyFrame is null) return;
            lock (sync)
            {
                uint missing = refreshFor;
                refreshFor = 0;
                if (Video is null || resumeAt != 0) return;
                // Keep predicting through ordinary ACK batches. After a long
                // capture jump the delta can dwarf an independent picture.
                bool drainingBatch = previousReceipt != 0 && received > previousReceipt &&
                    received - previousReceipt >= 4 && Pending <= 2;
                bool resumeMotion = motionStalled && received < sent &&
                    ((RecentProgress && Pending <= 4 && !drainingBatch) ||
                     (lastBuffered != 0 && Stopwatch.GetElapsedTime(lastBuffered).TotalMilliseconds <= 60 &&
                      Video.BufferedAfter(sent - Pending) >= 2));
                bool restart = CanRefresh && currentCodec == FrameCodec.Hevc420 &&
                    (resumeMotion || (drainWaitMs >= 160 && drainingBatch && RecentProgress)) &&
                    (lastRefresh == 0 || Stopwatch.GetElapsedTime(lastRefresh).TotalSeconds >= 2);
                if (!restart && (missing <= received || !Video.NeedsRefresh(missing))) return;
                MarkRefresh();
            }
            RequestKeyFrame();
        }

        // Either path can wake the same writer. Accept at most one unconfirmed
        // hint, for an outstanding picture on the active direct route.
        private void HintRepair(uint id)
        {
            lock (sync)
            {
                if (!RelayWindowEnabled || Video is null || resumeAt != 0 || repairAt != 0 ||
                    hintedRepair != 0 || id <= lastRepair || id <= received || id > sent) return;
                hintedRepair = id;
                QueueCopy(id);
            }
        }

        public void RequestRepair(uint id)
        {
            lock (sync)
            {
                if (!internet && Retry is null) return;
                if (id == 0)
                {
                    RelayRepairEnabled = true;
                    if ((Video ?? suspended) is { } path) EnableHints(path);
                    return;
                }
                if (id == hintedRepair)
                {
                    // UDP won. The writer may have already replied, or still
                    // need repairAt. Never enqueue a second TLS record.
                    lastRepair = id;
                    hintedRepair = 0;
                    return;
                }
                // TLS may deliver the original request and its replacement in
                // the same read. Only supersede an unstarted, obsolete batch.
                if (!RelayRepairEnabled || Video is null || resumeAt != 0 || hintedRepair != 0 ||
                    (repairAt != 0 && (!RelayWindowEnabled || id < repairAt + DirectVideo.RepairWindow)) ||
                    id <= lastRepair || id > sent + 1) throw new InvalidDataException("Unexpected relay repair request.");
                lastRepair = id;
                QueueCopy(id);
            }
        }

        // Under sync there is one pending slot in addition to the active write.
        // A replacement supersedes the pending request without adding a signal.
        private void QueueCopy(uint id)
        {
            bool signal = repairAt == 0 && !returnPending;
            repairAt = id;
            repairQueued = Stopwatch.GetTimestamp();
            copiesDone ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (signal) copyReady.Release();
        }

        public void ReturnWritten()
        {
            lock (sync)
            {
                returnPending = false;
                if (repairAt != 0) copyReady.Release();
            }
        }

        public async Task RunCopiesAsync(Stream tls, CancellationToken stop)
        {
            while (true)
            {
                await copyReady.WaitAsync(stop);
                using var write = CancellationTokenSource.CreateLinkedTokenSource(stop);
                write.CancelAfter(TimeSpan.FromSeconds(4));
                long waiting = Stopwatch.GetTimestamp();
                await RelayWriter.WaitAsync(write.Token);
                try
                {
                    uint id;
                    long queued;
                    DirectVideo path;
                    lock (sync)
                    {
                        id = repairAt;
                        queued = repairQueued;
                        repairAt = 0;
                        path = Video!;
                    }
                    long start = Stopwatch.GetTimestamp();
                    await path.CopyToRelayAsync(tls, id, RelayWindowEnabled, write.Token);
                    lock (sync)
                    {
                        writerWaitTime += Stopwatch.GetElapsedTime(waiting, start);
                        repairQueueTime += Stopwatch.GetElapsedTime(queued, start);
                        copyTime += Stopwatch.GetElapsedTime(start);
                        if (repairAt == 0)
                        {
                            copiesDone!.TrySetResult();
                            copiesDone = null;
                        }
                    }
                }
                finally { RelayWriter.Release(); }
            }
        }

        public (TimeSpan Copy, TimeSpan Queue, TimeSpan Writer) TakeCopyTiming()
        {
            lock (sync)
            {
                var timing = (copyTime, repairQueueTime, writerWaitTime);
                copyTime = repairQueueTime = writerWaitTime = TimeSpan.Zero;
                return timing;
            }
        }

        public void RequestRelay(uint next, uint cache)
        {
            lock (sync)
            {
                if (Video is null || resumeAt != 0 || next <= received || next > sent + 1) return;
                relayCache = RelayWindowEnabled ? cache : 0;
                resumeAt = next;
                WakeSender(RoomExit.Route);
            }
        }

        public void RequestUdp(uint relayPicture)
        {
            lock (sync)
            {
                if (suspended is null || resumeAt != 0 || relayPicture > sent || relayPicture < firstRelay) return;
                resumeAt = relayPicture;
                WakeSender(RoomExit.Route);
                // The initial LAN switch names the last fully read TCP picture.
                // Older phones can replace the decoder before its first receipt.
                // Count transport progress only, never a display or input grant.
                if (!internet && firstRelay == 1) Received(relayPicture, direct: true);
            }
        }

        private bool CanRefresh => RelayRefreshEnabled && RelayWindowEnabled &&
            RequestKeyFrame is not null && currentCodec is FrameCodec.H264 or FrameCodec.Hevc420;

        // Start a backed-up return on an independent picture so the phone
        // can resume UDP while it drains old TLS records in the background.
        public VideoFrame? CaptureRouteRefresh(Func<VideoFrame?> capture, double targetMbps)
        {
            // Choose the destination's budget before encoding its first IDR,
            // including switches which keep the existing prediction chain.
            if ((Video ?? suspended)?.VerifiedLocal == true)
                SetLocalVideo?.Invoke(Video is null);
            lock (sync)
            {
                if (!CanRefresh) return null;
                if (Video is { } direct)
                {
                    // The phone races UDP while RESUME_RELAY is in flight. An
                    // ordered receipt covers records it has already consumed.
                    // Keep their original positions in the replay bitmap, so
                    // a short remaining tail can carry the IDR we just sent.
                    if (currentCodec == FrameCodec.Hevc420 && received >= resumeAt &&
                        received - resumeAt < DirectVideo.Window)
                        relayCache |= (1u << (int)(received - resumeAt + 1)) - 1;
                    if (!direct.HasReplayBacklog(resumeAt, relayCache, currentCodec == FrameCodec.Hevc420 ? targetMbps : 0) ||
                        Stopwatch.GetElapsedTime(timestamps[resumeAt % History]).TotalMilliseconds < 150) return null;
                }
                else if (!earlyReturn && (sent == resumeAt || (currentCodec == FrameCodec.Hevc420 && sent - resumeAt <= 2 &&
                    Stopwatch.GetElapsedTime(timestamps[(resumeAt + 1) % History]).TotalMilliseconds < 50)))
                {
                    // A nearly drained relay already carries the references
                    // preceding the UDP marker. Keep the predictive chain.
                    return null;
                }
                MarkRefresh();
            }
            RequestKeyFrame!();
            return capture();
        }

        public async Task<byte[]?> SwitchRouteAsync(SslStream tls, CancellationToken stop, bool restart)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            await AcquireWriterAsync(deadline.Token);
            try
            {
                return await SwitchRouteLockedAsync(tls, deadline.Token, restart);
            }
            finally { RelayWriter.Release(); }
        }

        private async Task<byte[]?> SwitchRouteLockedAsync(SslStream tls, CancellationToken stop, bool restart)
        {
            byte[]? marker = null;
            if (Video is { } direct)
                await direct.ResumeAsync(tls, resumeAt, relayCache, stop, restart);
            else
            {
                // A zero-length picture on TLS is reserved for an explicitly requested
                // return to UDP. All older relay references precede it in the stream.
                marker = new byte[8];
                BinaryPrimitives.WriteUInt32BigEndian(marker.AsSpan(4), checked(sent + 1));
                suspended!.ResumeDirect(sent);
            }
            lock (sync)
            {
                if (marker is null) firstRelay = restart ? checked(sent + 1) : resumeAt;
                returnPending = marker is not null && restart;
                if (restart) replacedThrough = sent;
                earlyReturn = false;
                (Video, suspended) = (suspended, Video);
                resumeAt = 0;
                refreshFor = 0;
                lastWindowStall = lastBuffered = progressAt = 0;
                lastWasStallKey = false;
                stallKeyPicture = 0;
                baselineMs = receiptMs = latestMs = null;
                extraPictures = 0;
                startupThrough = sent;
            }
            // A verified UDP IDR can be sent before the ordered marker. A
            // dependent picture must leave its relay references in order.
            if (restart) return marker;
            if (marker is not null) await tls.WriteAsync(marker, stop);
            return null;
        }

        private const int History = 128;
        private readonly object sync = new();
        private readonly long[] timestamps = new long[History];
        private uint sent, received, tlsReceived, replacedThrough;
        // The sender alone updates and reads the cumulative byte counts.
        private readonly long[] sentBytes = new long[History];
        public void RecordSize(int bytes) =>
            sentBytes[sent % History] = sentBytes[(sent - 1) % History] + bytes;

        // A verified restart retires old references for pacing only.
        // It never acknowledges a frame or extends an input grant.
        private uint Pending => sent - Math.Max(received, replacedThrough);
        private FrameCodec? currentCodec;
        private uint firstPicture, startupThrough;
        private double? receiptMs, latestMs;
        private double? baselineMs;
        private readonly long approvedAt = Stopwatch.GetTimestamp();
        private double initialMs;
        // Wire values in the upper three bits of the negotiated pending byte.
        internal enum RoomExit : byte { None, Ack, Repair, Buffered, Refresh, Route, Probe, StallProbe }
        internal RoomExit LastRoomExit;
        private TaskCompletionSource<(long At, RoomExit Reason)>? room;
        // Timestamp the signal under sync, before the capture thread resumes.
        // Repair and route requests also wake it without advancing the ACK.
        private void WakeSender(RoomExit reason)
        {
            room?.TrySetResult((Stopwatch.GetTimestamp(), reason));
            room = null;
        }

        public async ValueTask AcquireWriterAsync(CancellationToken stop)
        {
            long start = Stopwatch.GetTimestamp();
            await RelayWriter.WaitAsync(stop);
            lock (sync) writerWaitTime += Stopwatch.GetElapsedTime(start);
        }
        private int extraPictures;
        private uint stallProbeThrough, stallKeyPicture, feedbackProbeThrough, repeatThrough;
        private bool lastWasStallKey;
        private uint extendedThrough;
        private long progressAt;
        public bool RecentProgress
        {
            get
            {
                long tick = Volatile.Read(ref progressAt);
                return tick != 0 && Stopwatch.GetElapsedTime(tick).TotalMilliseconds <= 60;
            }
        }
        public readonly TaskCompletionSource? CodecChosen = internet || savedPhone
            ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;

        public void ChooseCodec()
        {
            if (CodecChosen is null || CodecChosen.Task.IsCompleted) return;
            initialMs = Stopwatch.GetElapsedTime(approvedAt).TotalMilliseconds;
            CodecChosen.TrySetResult();
        }

        // Keep every outstanding reference in history. Space the final probes
        // and reserve one slot for a refresh when feedback returns.
        // Return true for a route switch, false for another capture slot.
        public async ValueTask<bool> WaitForRoomAsync(SslStream tls, int fps, double targetMbps,
            Func<TimeSpan, CancellationToken, ValueTask>? waitForFrame, CancellationToken stop)
        {
            if (!internet && !AndroidVideoRequested) return false;
            long probeStart = 0;
            uint? blockedAt = null;
            while (true)
            {
                Task<(long At, RoomExit Reason)>? available = null;
                bool stallProbe = false, feedbackProbe = false;
                uint feedbackMark = 0;
                int delay = 6000;
                Task? drain = null;
                lock (sync)
                {
                    if (!internet && Video is null && suspended is null)
                    {
                        // A local TCP write can finish long before the phone decodes it.
                        // Leave room for receipts every third picture, then wait before
                        // capturing again. Never drop an encoded reference to catch up.
                        if (Pending < (fps > 60 ? 8 : 6)) return false;
                        room ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                        available = room.Task;
                    }
                    else if (resumeAt != 0)
                    {
                        if (copiesDone is null) return true;
                        drain = copiesDone.Task;
                    }
                    else
                    {
                        double ms = baselineMs ?? (Video is null ? Math.Min(initialMs, 150) : 80);
                        int limit = Math.Clamp((int)Math.Ceiling(ms * fps / 1000) + 5, 6, DirectVideo.Window);
                        uint through = sent - Pending;
                        long outstanding = sentBytes[sent % History] - sentBytes[through % History];
                        long withProbe = outstanding + (long)Math.Ceiling(targetMbps * 125_000 / fps);
                        double oldest = through < sent ? Stopwatch.GetElapsedTime(timestamps[(through + 1) % History]).TotalMilliseconds : 0;
                        bool full = through < sent && DeliveryBudgetFull(Video is not null, ms, targetMbps, oldest, outstanding);
                        double delayLimit = ms + 2 * VideoAdaptation.RisingDelayMs;
                        double feedback = Math.Max(latestMs ?? double.PositiveInfinity, receiptMs ?? double.PositiveInfinity);
                        bool healthyBeforeGap = full && received >= fps && progressAt != 0 && feedback < delayLimit;
                        if (Video is null) limit = Math.Min(limit, 10);
                        if (Video is { } path && RelayWindowEnabled)
                        {
                            // A short feedback interruption earns two slots on
                            // recovery. A proven hole earns up to five more.
                            int bonus = lastWindowStall != 0 && Stopwatch.GetElapsedTime(lastWindowStall).TotalSeconds < 2 ? 2 : 0;
                            int buffered = path.BufferedAfter(through, out int bufferedBytes);
                            limit = Math.Min(DirectVideo.Window, limit + bonus + Math.Min(5, buffered));
                            // A late selective report can reach us after the
                            // phone's refresh-request deadline. Use the reserved
                            // IDR slot only for a confirmed, still missing head.
                            if (refreshFor == 0 && buffered >= 2 && received != 0 && through == received &&
                                CanRefresh && currentCodec == FrameCodec.Hevc420 && fps >= 50 &&
                                oldest >= (buffered >= 4 ? 75 : 100) && lastBuffered != 0 &&
                                Stopwatch.GetElapsedTime(lastBuffered).TotalMilliseconds <= 60 &&
                                (lastRefresh == 0 || Stopwatch.GetElapsedTime(lastRefresh).TotalSeconds >= 2) &&
                                path.NeedsRefresh(through + 1))
                                refreshFor = through + 1;
                            if (refreshFor != 0 && sent - received < DirectVideo.Window) return false;
                            // Spend each advancing high-water mark at most once
                            // and keep the recovery slot in history.
                            if (full && CanRefresh && currentCodec == FrameCodec.Hevc420 && fps >= 50 &&
                                targetMbps > 0 && received > extendedThrough &&
                                Pending < limit + 2 && sent - received < DirectVideo.Window - 1)
                            {
                                // A short pause in otherwise healthy feedback can
                                // fill a whole group before the next ACK arrives.
                                // Spend only the last unused cumulative ACK.
                                bool briefGap = healthyBeforeGap && targetMbps > 2 && Pending >= 5 && extraPictures == 0 &&
                                    Stopwatch.GetElapsedTime(progressAt).TotalMilliseconds <= 125;
                                bool advancing = (RecentProgress || briefGap) &&
                                    !DeliveryBudgetFull(true, ms, targetMbps, oldest, withProbe, advancing: true);
                                // At low rates a single paced refresh can exceed both
                                // the byte budget and the 60 ms freshness interval.
                                // Accept progress that was fresh when its send began.
                                bool paced = targetMbps is >= 1 and < 2 && sent - received == 1 &&
                                    outstanding <= DirectVideo.LowRateBurstBytes && oldest < 110 && progressAt != 0 &&
                                    Stopwatch.GetElapsedTime(progressAt, timestamps[sent % History]).TotalMilliseconds <= 60;
                                // When a batch drains the window, the last one or
                                // two timestamps can still be hundreds of ms old.
                                // Spend one new ACK without another probe timeout.
                                // Even at moderate HEVC rates a partial ACK can
                                // leave a group older than the usual age limit.
                                // Replace one acknowledged picture within the
                                // normal byte budget and the short-pause age cap.
                                bool drained = blockedAt is uint start && received > start && RecentProgress &&
                                    ((received - start >= 4 && Pending <= 2) ||
                                     (targetMbps >= 2 && received >= fps &&
                                      Pending <= limit && oldest < 260)) &&
                                    !DeliveryBudgetFull(true, ms, targetMbps, 0, withProbe);
                                // An ACK for part of the pre-probe group can leave
                                // its oldest timestamp stale. Permit one successor
                                // to a verified stall IDR, within the byte window.
                                bool recovering = lastWasStallKey && received > stallProbeThrough &&
                                    RecentProgress && buffered == 0 && Pending <= 10 &&
                                    Stopwatch.GetElapsedTime(timestamps[sent % History]).TotalMilliseconds < 320 &&
                                    withProbe <= Math.Min(128 * 1024, Math.Max(48 * 1024, targetMbps * 125 * 200));
                                if (advancing || paced || drained || recovering)
                                {
                                    extendedThrough = received;
                                    return false;
                                }
                            }
                            // A confirmed hole can make the oldest timestamp stale
                            // while packets are still reaching the phone. Credit only
                            // complete records, retaining the chain and an IDR slot.
                            if (full && CanRefresh && buffered >= 2 && lastBuffered != 0 &&
                                Pending < limit && sent - received < DirectVideo.Window - 1 &&
                                !DeliveryBudgetFull(true, ms, targetMbps, Stopwatch.GetElapsedTime(lastBuffered).TotalMilliseconds,
                                    outstanding - bufferedBytes)) return false;
                            // Only extend a quiet route's budget. A single fast
                            // receipt during a sustained backlog isn't enough.
                            double timely = ms + VideoAdaptation.RisingDelayMs;
                            if (!full && sent - received >= limit && baselineMs.HasValue &&
                                path.HasBurstRoom(received, fps, targetMbps,
                                    timelyFeedback: latestMs < timely && receiptMs < timely,
                                    allowRefresh: CanRefresh)) return false;
                        }
                        if (!full && Pending < limit) return false;
                        bool motion = CanRefresh && fps >= 50 && baselineMs.HasValue;
                        // One oversized picture can fill the entire window,
                        // including during replay. Spend one fresh cumulative
                        // ACK on a successor, never a duplicate or a retired ID.
                        if (full && CanRefresh && currentCodec == FrameCodec.Hevc420 && fps >= 50 &&
                            targetMbps > 2 && (Video is not null || suspended is not null) &&
                            Pending == 1 && received > Math.Max(extendedThrough, replacedThrough) &&
                            RecentProgress && oldest < 1000 && withProbe <= 224 * 1024 &&
                            DeliveryBudgetFull(Video is not null, ms, targetMbps, 0, outstanding))
                        {
                            extendedThrough = received;
                            return false;
                        }
                        // A short relay detour has a smaller budget. Each
                        // advancing receipt can release one more picture.
                        bool lowHevc = motion && currentCodec == FrameCodec.Hevc420 && targetMbps is >= 1 and <= 2;
                        if (lowHevc && Video is null && suspended is not null && Pending <= limit &&
                            received > extendedThrough && RecentProgress &&
                            !DeliveryBudgetFull(false, ms, targetMbps, oldest, withProbe, advancing: true))
                        {
                            extendedThrough = received;
                            return false;
                        }
                        blockedAt ??= received;
                        room ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                        available = room.Task;
                        // One overdue ACK can outlive the rest of the queue.
                        // Let a fresh successor expose a hole or elicit a new
                        // cumulative ACK. Leave byte credit for the probe.
                        bool probeAge = full && motion && Video is not null && Pending <= 4 &&
                            !DeliveryBudgetFull(true, ms, targetMbps, 0, withProbe);
                        // When ACKs trickle in, the next oldest picture may
                        // already be stale. Allow one spaced probe past the age
                        // limit only if it fits the normal byte budget.
                        int probeMs = 20 * (extraPictures + 1);
                        // Before the first ACK there is no RTT estimate. A large
                        // opening IDR can fill the normal window by picture nine.
                        // Allow the same two spaced probes, pricing each successor.
                        bool probeGroup = full && Video is not null && CanRefresh && currentCodec == FrameCodec.Hevc420 &&
                            fps >= 50 && firstPicture == 1 && received == 0 && sent is >= 5 and < 12 &&
                            oldest + probeMs < 300 && withProbe <= Math.Min(96_000, targetMbps * 125 * 250);
                        // At 40 to 49 fps a small group can age past the
                        // ACK deadline. Let one successor elicit feedback,
                        // reserving the refresh slot and pricing its bytes.
                        if (full && Video is not null && CanRefresh && currentCodec == FrameCodec.Hevc420 &&
                            fps is >= 40 and < 50 && targetMbps is >= 1 and <= 2 &&
                            baselineMs.HasValue && progressAt != 0 && extraPictures == 0 &&
                            Pending is >= 5 and <= 8 && sent - received < DirectVideo.Window - 1 &&
                            oldest + probeMs < 220 && withProbe <= targetMbps * 125 * 200)
                            probeGroup = true;
                        if (full && motion && Video is not null && currentCodec == FrameCodec.Hevc420 && targetMbps >= 1 &&
                            Pending >= 5 && progressAt != 0)
                        {
                            double silence = Stopwatch.GetElapsedTime(progressAt).TotalMilliseconds;
                            bool fast = targetMbps > VideoAdaptation.InternetBitrateMbps;
                            bool advancing = fast ? RecentProgress && extraPictures == 0 && received >= fps
                                : silence <= Math.Clamp(ms + 4000.0 / fps, 100, 120);
                            // Batched mobile ACKs can leave a healthy path idle
                            // for several periods. Price the next picture and
                            // the probe delay before allowing either spaced send.
                            // A second, more widely spaced send can use the
                            // same 250 ms byte budget as a timely motion burst.
                            int burstMs = extraPictures == 1 ? 250 : 225;
                            bool shortPause = healthyBeforeGap && targetMbps >= 2 && silence + probeMs <= 220 &&
                                Pending < Math.Min(12, limit + 3) && oldest + probeMs < 260 &&
                                withProbe <= Math.Min(192 * 1024, targetMbps * 125 * burstMs);
                            // On a thin route a brief feedback blackout can fill
                            // the byte window before the picture window. Space
                            // two attempts, budgeting the next picture as well.
                            if (shortPause || (lowHevc && Pending < Math.Min(12, limit + 3) && oldest + probeMs < 280 &&
                                withProbe <= Math.Min(48_000, targetMbps * 125 * 250)))
                                probeGroup = true;
                            else if (advancing && Pending < limit + 2)
                                probeGroup = !DeliveryBudgetFull(true, ms, targetMbps, oldest + probeMs, withProbe, advancing: true);
                            if (!probeGroup && !fast && advancing && Pending < limit + 2 && extraPictures == 0 && oldest + probeMs < 320)
                                probeGroup = !DeliveryBudgetFull(true, ms, targetMbps, 0, withProbe);
                        }
                        // A phone that started on the ordered stream has no
                        // suspended UDP path. After a healthy second, bridge a
                        // batched ACK with at most two paced pictures (20/40 ms).
                        // Budget both the waiting time and the next picture.
                        bool primaryRelay = internet && AndroidVideoRequested && motion &&
                            Video is null && suspended is null && currentCodec == FrameCodec.Hevc420 &&
                            received >= fps && received > startupThrough && received != repeatThrough &&
                            progressAt != 0 && feedback < delayLimit && targetMbps is >= 1 and <= 5 &&
                            Pending is >= 1 and <= 11 && extraPictures < 2 &&
                            oldest + probeMs <= 160 && withProbe <= Math.Min(60_000, targetMbps * 125 * 160);
                        // The first relay IDR and deltas can exhaust the normal
                        // budget before any new receipt. Space probes at 20,
                        // 40 and 60 ms, retaining the byte and age bounds.
                        // A just-replayed tail was timed on UDP. Give it one
                        // successor on TLS even when its old timestamp is stale.
                        bool relayProbe = Video is null && suspended is not null && CanRefresh && fps >= 50 &&
                            currentCodec == FrameCodec.Hevc420 && targetMbps is >= 1 and <= 2 &&
                            firstRelay > 1 && withProbe <= 36_000 &&
                            ((replacedThrough == firstRelay - 1 && received < firstRelay &&
                              Pending is >= 1 and <= 5 && extraPictures < 3 && oldest + probeMs < 220) ||
                             (received >= firstRelay && sent == startupThrough && Pending is 1 or 2 && extraPictures == 0));
                        relayProbe |= primaryRelay;
                        if (!relayProbe && motion && Video is null && suspended is not null &&
                            currentCodec == FrameCodec.Hevc420 && firstRelay > 1 && received >= firstRelay &&
                            received > startupThrough && received > replacedThrough && received != repeatThrough &&
                            progressAt != 0 && feedback < delayLimit &&
                            FeedbackProbes.RelayAllowed(Pending, extraPictures, oldest, withProbe, targetMbps))
                        {
                            relayProbe = true;
                            probeMs = FeedbackProbes.RelayIntervalMs;
                        }
                        bool directProbe = (!full || probeAge || probeGroup) && Video is not null &&
                            extraPictures < (motion && !full ? 3 : 2) && sent - received < DirectVideo.Window - (motion ? 1 : 0);
                        // After the ordinary probes, a missing ACK can leave both
                        // sides waiting. Budget one independent picture per real
                        // high-water mark, leaving the reference window intact.
                        // At high rates an ordinary burst can already fill 192 KiB.
                        // Only a signed repeat after a stall can use extra room for
                        // the last in-flight picture and the 32 KiB IDR reserve.
                        bool quietRepeat = received == repeatThrough && oldest >= 150;
                        if (!directProbe && motion && healthyBeforeGap && Video is not null &&
                            currentCodec == FrameCodec.Hevc420 && received > replacedThrough &&
                            received != repeatThrough && received > stallProbeThrough &&
                            Video.BufferedAfter(received) == 0 &&
                            FeedbackProbes.Allowed(Pending, extraPictures, oldest, withProbe, targetMbps))
                        {
                            directProbe = probeGroup = true;
                            probeMs = fps == 60
                                ? FeedbackProbes.DirectInterval(Pending, extraPictures, oldest)
                                : FeedbackProbes.IntervalMs;
                        }
                        int recoveryLimit = quietRepeat && targetMbps >= 7 ? 256 * 1024 : 192 * 1024;
                        // A longer baseline RTT can fill twelve slots before the
                        // two paced probes. Keep a full repair window in reserve.
                        int recoveryPictures = quietRepeat
                            ? Math.Clamp(limit + 2, 12, DirectVideo.Window - DirectVideo.RepairWindow) : 12;
                        stallProbe = !directProbe && motion && Video is not null &&
                            currentCodec == FrameCodec.Hevc420 && targetMbps >= 1 &&
                            progressAt != 0 && received >= fps && received > Math.Max(stallProbeThrough, replacedThrough) &&
                            Pending >= 5 && Pending <= recoveryPictures && sent - received < DirectVideo.Window - 1 &&
                            outstanding + 32 * 1024 <= Math.Min(recoveryLimit, Math.Max(64 * 1024, targetMbps * 125 * 300)) &&
                            (lastRefresh == 0 || Stopwatch.GetElapsedTime(lastRefresh).TotalSeconds >= 2);
                        // Before the first new relay receipt, allow one spaced
                        // successor for the whole detour. Replayed UDP receipts
                        // cannot renew it. Keep the byte and history reserves.
                        bool detour = Video is null && suspended is not null && firstRelay > 1 &&
                            received <= startupThrough;
                        feedbackMark = detour ? startupThrough : received;
                        // Auto quality can drop below 50 fps while UDP still has
                        // stale ACKs. Keep the single delayed probe on thin links.
                        feedbackProbe = !directProbe && !relayProbe && !stallProbe && CanRefresh &&
                            currentCodec == FrameCodec.Hevc420 && targetMbps >= 1 &&
                            (fps >= 50 || (Video is not null && fps >= 30 && targetMbps <= 2)) &&
                            received >= Math.Max(fps, 50) && feedbackMark > feedbackProbeThrough &&
                            ((detour && Pending is 5 or 6) || (progressAt != 0 && received > replacedThrough)) &&
                            sent - received < DirectVideo.Window - 1 &&
                            (Video is not null
                                ? Pending is >= 1 and <= 12 &&
                                  withProbe <= Math.Min(128 * 1024, Math.Max(48 * 1024, targetMbps * 125 * 200))
                                : suspended is not null && (detour || received >= firstRelay) && Pending is >= 1 and <= 6 &&
                                  withProbe <= 36_000);
                        if (relayProbe || directProbe || stallProbe || feedbackProbe)
                        {
                            // A repair can wake the writer without clearing any
                            // send slots. Keep the original probe deadline.
                            if (probeStart == 0) probeStart = Stopwatch.GetTimestamp();
                            // The phone made progress during this wait but even
                            // the next unacknowledged picture is already stale.
                            // Spend the same single IDR allowance immediately.
                            bool resumed = received > blockedAt.Value && RecentProgress && oldest >= 150;
                            int interval = (motion && !full || probeGroup || relayProbe) ? probeMs : 2 * probeMs;
                            if (directProbe && probeGroup && motion && healthyBeforeGap && fps == 60 &&
                                interval <= 40 && currentCodec == FrameCodec.Hevc420 && Pending >= 5 &&
                                received > replacedThrough && received != repeatThrough && received > stallProbeThrough &&
                                Video!.BufferedAfter(received) == 0)
                                interval = FeedbackProbes.Remaining(interval, fps,
                                    Stopwatch.GetElapsedTime(timestamps[sent % History], probeStart).TotalMilliseconds);
                            if (feedbackProbe) interval = Video is null && firstRelay > 1 ? 75 : 275;
                            else if (stallProbe)
                            {
                                // Give a previously clear route two feedback trips
                                // and one frame. Keep the longer allowance for a
                                // thin link or a queue that was already growing.
                                interval = 200;
                                // A repeated arrival can shorten only this already
                                // budgeted IDR. It grants no credit or fresh RTT.
                                if (resumed || quietRepeat) interval = 0;
                                else if (healthyBeforeGap && targetMbps >= 2)
                                {
                                    interval = Math.Clamp((int)Math.Ceiling(2 * feedback + 1000.0 / fps), 110, 200);
                                    // The window can fill before both ordinary probes fit.
                                    // Credit at most their 20 + 40 ms of ACK silence before
                                    // this wait. Still leave a feedback trip and a frame.
                                    if ((Pending >= 10 || extraPictures >= 2) && targetMbps <= VideoAdaptation.InternetBitrateMbps)
                                    {
                                        int credit = (int)Math.Clamp(Stopwatch.GetElapsedTime(progressAt, probeStart).TotalMilliseconds, 0, 60);
                                        interval = Math.Max(interval - credit, (int)Math.Ceiling(feedback + 1000.0 / fps));
                                    }
                                }
                            }
                            delay = Math.Max(0, interval - (int)Stopwatch.GetElapsedTime(probeStart).TotalMilliseconds);
                        }
                    }
                }
                if (available is null)
                {
                    // Only an ordered route change needs the completed prefix.
                    await drain!.WaitAsync(stop);
                    return true;
                }
                long waitingAt = Stopwatch.GetTimestamp();
                try
                {
                    var timeout = TimeSpan.FromMilliseconds(delay);
                    if (StageLatest is { } stage && delay > 1000 / fps)
                    {
                        // Refresh the one raw GPU surface on the encoder owner.
                        // Keep a fixed deadline, including time spent capturing.
                        long start = Stopwatch.GetTimestamp();
                        var cadence = TimeSpan.FromSeconds(1.0 / fps);
                        using var clock = CancellationTokenSource.CreateLinkedTokenSource(stop);
                        for (var due = cadence; due < timeout && !available.IsCompleted; due += cadence)
                        {
                            var left = due - Stopwatch.GetElapsedTime(start);
                            if (left <= TimeSpan.Zero) continue;
                            var tick = waitForFrame is null ? Task.Delay(left, clock.Token)
                                : waitForFrame(left, clock.Token).AsTask();
                            if (await Task.WhenAny(available, tick) == available)
                            {
                                // Unregister before the frame or packet pacer reuses this timer.
                                clock.Cancel();
                                try { await tick; }
                                catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
                                break;
                            }
                            await tick;
                            if (Stopwatch.GetElapsedTime(start) >= timeout) break;
                            long staging = Stopwatch.GetTimestamp();
                            stage();
                            StageTime += Stopwatch.GetElapsedTime(staging);
                        }
                        timeout -= Stopwatch.GetElapsedTime(start);
                        if (timeout < TimeSpan.Zero) timeout = TimeSpan.Zero;
                    }
                    var signal = await available.WaitAsync(timeout, stop);
                    // An ACK can race the release of sync before we start waiting.
                    long at = Math.Max(waitingAt, signal.At);
                    LastRoomExit = signal.Reason;
                    if (signal.Reason == RoomExit.Ack) AckWaitTime += Stopwatch.GetElapsedTime(waitingAt, at);
                    WakeTime += Stopwatch.GetElapsedTime(at);
                }
                catch (TimeoutException) when (delay <= 80 || stallProbe || feedbackProbe)
                {
                    lock (sync)
                    {
                        if (room?.Task != available) continue;
                        extraPictures++;
                        if (feedbackProbe) feedbackProbeThrough = feedbackMark;
                        LastRoomExit = stallProbe ? RoomExit.StallProbe : RoomExit.Probe;
                        if (stallProbe)
                        {
                            stallProbeThrough = received;
                            MarkRefresh();
                        }
                    }
                    if (stallProbe) RequestKeyFrame!();
                    return false;
                }
                finally { RoomTime += Stopwatch.GetElapsedTime(waitingAt); }
            }
        }
        public volatile bool AndroidVideoRequested;
        public volatile bool SparseVideoRequested;
        public volatile bool MixedTextRequested;
        public volatile bool LargeMixedTextRequested;
        public volatile bool ScrollRequested;
        public volatile bool TimingRequested;
        private long displayReceipt;
        private bool detailRequested, detailAttempted;

        // A successful presentation can authorize a compact confirmation of
        // this exact picture. Ordinary network receipts never authorize it.
        public long Displayed(uint count, bool refine)
        {
            lock (sync)
            {
                if (count == 0 || count != sent) return 0;
                long sentAt = timestamps[count % History];
                // A late confirmation must not keep an old picture alive
                // when control needs a fresh frame to resume.
                if (Stopwatch.GetElapsedTime(displayReceipt != 0 ? displayReceipt : sentAt) >= PreviewFreshness.MaximumAge)
                    return 0;
                displayReceipt = Stopwatch.GetTimestamp();
                detailRequested |= refine;
                return sentAt;
            }
        }

        public bool TakeDetailRequest()
        {
            lock (sync)
            {
                if (!detailRequested || detailAttempted) return false;
                detailAttempted = true;
                return true;
            }
        }

        public uint ConfirmedPicture()
        {
            lock (sync)
                return displayReceipt != 0 && Stopwatch.GetElapsedTime(displayReceipt) < TimeSpan.FromMilliseconds(450)
                    ? sent : 0;
        }

        public uint Sending(long began, FrameCodec codec, bool stallKey = false)
        {
            lock (sync)
            {
                if (codec != currentCodec)
                {
                    currentCodec = codec;
                    firstPicture = sent + 1;
                    progressAt = 0;
                    latestMs = receiptMs = null;
                    baselineMs = null;
                }
                displayReceipt = 0;
                detailRequested = detailAttempted = false;
                uint pending = Pending;
                lastIdle = 0;
                timestamps[++sent % History] = began;
                lastWasStallKey = stallKey;
                if (stallKey) stallKeyPicture = sent;
                return pending;
            }
        }

        public long Received(uint count, bool direct = false)
        {
            double elapsed;
            long sentAt;
            lock (sync)
            {
                if (count > sent || count <= tlsReceived || (direct && count <= received)) return 0;
                if (!direct) tlsReceived = count;
                // The first copy drives pacing. Only a new receipt on the
                // pinned TLS connection can refresh keyboard/mouse permission.
                if (count <= received)
                {
                    if (sent - count >= History) return 0;
                    long original = timestamps[count % History];
                    return Stopwatch.GetElapsedTime(original) < PreviewFreshness.MaximumAge ? original : 0;
                }
                // Pictures already in flight at the first decoder response
                // include startup time. Still count backlog and acknowledge
                // control, but measure steady delivery on later pictures.
                if (received < firstPicture && count >= firstPicture)
                    startupThrough = sent;
                received = count;
                if (Video is not null && extraPictures > 0) lastWindowStall = Stopwatch.GetTimestamp();
                // Delayed cumulative feedback alone cannot prove a missing
                // reference. Only RecoveryProgress can request a direct IDR.
                if (count > replacedThrough) extraPictures = 0;
                WakeSender(RoomExit.Ack);
                if (sent - count >= History) return 0;
                sentAt = timestamps[count % History];
                elapsed = Stopwatch.GetElapsedTime(sentAt).TotalMilliseconds;
                // A receipt for a replayed picture is real progress even
                // though its pre-switch send time cannot measure relay RTT.
                if (count >= firstPicture && (count > startupThrough ||
                    (Video is null && suspended is not null && count >= firstRelay)))
                    Volatile.Write(ref progressAt, Stopwatch.GetTimestamp());
                if (count >= firstPicture && count > startupThrough)
                {
                    latestMs = elapsed;
                    receiptMs = receiptMs.HasValue ? receiptMs.Value * 0.75 + elapsed * 0.25 : elapsed;
                    if (internet || Video is not null) baselineMs = Math.Min(elapsed, (baselineMs ?? elapsed) + 0.05);
                }
            }
            if (VideoTrace.Log.IsEnabled()) VideoTrace.Log.FrameReceipt(count, elapsed);
            return !direct && elapsed < PreviewFreshness.MaximumAge.TotalMilliseconds ? sentAt : 0;
        }

        public VideoDelivery Snapshot(FrameCodec codec, TimeSpan writeTime)
        {
            lock (sync)
                return new VideoDelivery(codec, writeTime, received == 0 ? null :
                    (int)Math.Min(1000, Pending) - (Video?.BufferedAfter(received) ?? 0),
                    receiptMs.HasValue ? TimeSpan.FromMilliseconds(receiptMs.Value) : null)
                    { BaselineReceiptTime = baselineMs.HasValue ? TimeSpan.FromMilliseconds(baselineMs.Value) : null,
                      ReceiptNumber = received,
                      LatestReceiptTime = latestMs.HasValue ? TimeSpan.FromMilliseconds(latestMs.Value) : null,
                      OldestPendingAge = Video is not null && baselineMs.HasValue && Pending > 0
                          ? Stopwatch.GetElapsedTime(timestamps[(sent - Pending + 1) % History]) : null,
                      WireBytes = Video?.TakeWireBytes() ?? 0,
                      SharedPause = Video?.TakeSharedPause() ?? false,
                      DirectMedia = Video is not null,
                      RelayFallback = internet && Video is null && (suspended is not null || Retry is not null),
                      AcceptsSparseVideo = SparseVideoRequested, AcceptsMixedText = MixedTextRequested,
                      AcceptsLargeMixedText = LargeMixedTextRequested, AcceptsScroll = ScrollRequested };
        }
    }

    private static async Task SendFramesAsync(SslStream tls, Socket socket, Func<VideoFrame?> capture, InputGrant? grant,
        Func<int> frameRate, Func<bool> viewerDrawsPointer, VideoReceipts receipts,
        Action<VideoDelivery>? videoDelivery, Func<TimeSpan, CancellationToken, ValueTask>? waitForFrame,
        Func<CancellationToken, ValueTask<bool>>? waitForSource, Func<bool>? confirmUnchanged, Func<Task<ReadOnlyMemory<byte>>>? stillText, CancellationToken stop)
    {
        var header = new byte[HeaderSize + PointerSize + PointerSize + 12 + 8 + 8 + 1 + 8 + 1];
        long previousSend = 0, lastSkipped = 0;
        double suppressedMs = 0;
        VideoDelivery previous = default;
        static ushort Tenths(TimeSpan duration) => (ushort)Math.Clamp(duration.Ticks / 1000, 0, ushort.MaxValue);
        // SIO_TCP_INFO v0 exposes the unacknowledged byte count at offset 28.
        const int tcpInfo = unchecked((int)0xd8000027);
        var version = new byte[4];
        var info = new byte[88];
        bool checkDelivery = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063)
            && waitForFrame != null && tls.SslProtocol == SslProtocols.Tls13;
        int previousRate = 0;
        double lastTargetMbps = 0;
        long lastConfirmation = 0;
        Task<ReadOnlyMemory<byte>>? refinement = null;
        uint refinementFor = 0;
        double deadline = 0;
        // Internet viewers and negotiated saved phones choose a codec before
        // reading video. Legacy LAN viewers can wait for the first picture.
        if (receipts.CodecChosen is { } chosen)
            await chosen.Task.WaitAsync(TimeSpan.FromSeconds(6), stop);
        if (receipts.Video?.VerifiedLocal == true) receipts.SetLocalVideo?.Invoke(true);
        while (true)
        {
            if (receipts.Retry is { } retry) await retry.WritePendingAsync(tls, stop);
            int rate = Math.Clamp(frameRate(), 1, MaximumFramesPerSecond);
            double interval = (double)Stopwatch.Frequency / rate;
            long now = Stopwatch.GetTimestamp();
            // WGC already selects a surface for each encoder slot. Waiting on
            // another clock here can leave a ready frame behind for an entire
            // refresh. A reduced adaptive rate still uses the send timer.
            // A presentation receipt can arrive during the wait. Check it
            // only once the next capture or idle deadline is ready.
            if (waitForSource is not null && await waitForSource(stop))
                deadline = now = Stopwatch.GetTimestamp();
            else if (rate != previousRate)
            {
                deadline = now + interval;
            }
            previousRate = rate;

            // Keep a fractional, monotonic deadline so 16.67 ms does not become a 16 ms timer.
            while (now < deadline)
            {
                double wait = (deadline - now) * 1000 / Stopwatch.Frequency;
                if (waitForFrame is null)
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(wait)), stop);
                else
                    await waitForFrame(TimeSpan.FromMilliseconds(wait), stop);
                now = Stopwatch.GetTimestamp();
            }
            long beforeRoom = now;
            bool resuming = await receipts.WaitForRoomAsync(tls, rate, lastTargetMbps, waitForFrame, stop);
            now = Stopwatch.GetTimestamp();
            VideoFrame? recovery = null;
            byte[]? returnMarker = null;
            if (resuming)
            {
                recovery = receipts.CaptureRouteRefresh(capture, lastTargetMbps);
                long switching = Stopwatch.GetTimestamp();
                returnMarker = await receipts.SwitchRouteAsync(tls, stop, recovery is { } candidate && DirectVideo.Independent(candidate));
                receipts.SwitchTime += Stopwatch.GetElapsedTime(switching);
                deadline = now = Stopwatch.GetTimestamp();
                if (recovery is null) continue;
            }
            stop.ThrowIfCancellationRequested();
            deadline += interval;
            if (deadline <= now)
                deadline = now + interval;

            // Probing the capture item for another idle confirmation can
            // block a newly arrived frame while the last snapshot is busy.
            // Let normal capture handle motion and suppress repeats instead.
            if (recovery is null && confirmUnchanged is not null && receipts.SparseVideoRequested && refinement is not { IsCompleted: false })
            {
                uint count = receipts.ConfirmedPicture();
                if (count != 0 && confirmUnchanged())
                {
                    // A busy compositor can deliver the very same pixels at
                    // full refresh. Still check every candidate for changes.
                    if (lastConfirmation != 0 && Stopwatch.GetElapsedTime(lastConfirmation) < TimeSpan.FromMilliseconds(125))
                        continue;
                    // Keep capturing while the CPU refines a single snapshot.
                    // Only attach the result to a confirmation of that revision.
                    if (refinement is not null && refinementFor != count)
                    {
                        await refinement; // Already complete. Discard the superseded snapshot.
                        refinement = null;
                    }
                    if (refinement is null && stillText is not null && receipts.TakeDetailRequest())
                    {
                        refinementFor = count;
                        refinement = stillText();
                    }
                    ReadOnlyMemory<byte> detail = default;
                    if (refinement is { IsCompleted: true })
                    {
                        detail = await refinement;
                        refinement = null;
                    }
                    if (detail.Length > MaximumStillText) throw new InvalidDataException("Oversized still text update.");
                    if (!detail.IsEmpty && !confirmUnchanged()) continue;
                    BinaryPrimitives.WriteUInt32BigEndian(header, Unchanged | (uint)detail.Length);
                    BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(4), grant?.FramePermission ?? 0);
                    BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(HeaderSize), count);
                    using var confirm = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    confirm.CancelAfter(TimeSpan.FromSeconds(4));
                    await tls.WriteAsync(header.AsMemory(0, HeaderSize + PointerSize), confirm.Token);
                    if (!detail.IsEmpty) await tls.WriteAsync(detail, confirm.Token);
                    lastConfirmation = Stopwatch.GetTimestamp();
                    continue;
                }
            }
            // Limit post-wait motion spikes before encoding. Preserve the
            // longer thresholds where an IDR consumes much of the budget.
            double waitMs = Stopwatch.GetElapsedTime(beforeRoom, now).TotalMilliseconds;
            bool motion = !resuming && rate >= 50 && previous.SendInterval > TimeSpan.Zero;
            receipts.RefreshIfBlocked(motion && lastTargetMbps >= 1 && previous.SendInterval.TotalMilliseconds < 50 &&
                waitMs >= (lastTargetMbps < 1.5 ? 180 : lastTargetMbps <= 2 ? 110 : 80),
                previous.ReceiptNumber, drainWaitMs: motion && lastTargetMbps >= 2 ? waitMs : 0);
            // A rejected refresh is still a reference for future pictures.
            // Send it after ordinary replay instead of encoding a second time.
            var frame = recovery ?? capture();
            stop.ThrowIfCancellationRequested();
            if (frame is not { } encoded)
            {
                if (previousSend != 0 && receipts.ActivityRequested && receipts.SkippedIdle?.Invoke() == true)
                {
                    // Account only for capture slots deliberately skipped. A
                    // slow write, missing ACK or encoder wait earns no credit.
                    // WGC can wake several times inside a capped send slot.
                    double slotMs = 1000.0 / rate;
                    if (lastSkipped != 0)
                        slotMs = Math.Min(slotMs, Stopwatch.GetElapsedTime(lastSkipped, beforeRoom).TotalMilliseconds);
                    suppressedMs = Math.Min(180, suppressedMs + slotMs);
                    lastSkipped = beforeRoom;
                    receipts.SuppressedRepeat();
                }
                continue;
            }
            // The first capture applies the negotiated Android profile. The
            // viewer configures MediaCodec from this picture's timing header.
            if (previousSend == 0) rate = Math.Clamp(frameRate(), 1, MaximumFramesPerSecond);
            var data = encoded.Data;
            if (data.IsEmpty || data.Length > MaximumFrame)
                throw new InvalidDataException("The host could not encode a frame within the size limit.");
            var flags = encoded.Codec switch {
                FrameCodec.H264 => H264Mask, FrameCodec.Hevc444 => Hevc444Mask, FrameCodec.Hevc420 => Hevc420Mask,
                FrameCodec.Jpeg => 0u, _ => throw new InvalidDataException("Unknown video codec.")
            };
            int headerLength = HeaderSize;
            if (encoded.Pointer is { } pointer && viewerDrawsPointer())
            {
                flags |= PointerMask;
                headerLength += PointerSize;
                BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(HeaderSize), pointer.X);
                BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(HeaderSize + 2), pointer.Y);
            }
            if (encoded.Scroll)
            {
                if (!receipts.ScrollRequested || encoded.Codec != FrameCodec.Hevc444 ||
                    !encoded.MixedText.IsEmpty || data.Length > MaximumScroll)
                    throw new InvalidDataException("Invalid scroll frame.");
                flags |= ScrollMask;
            }
            ulong framePermission = grant?.FramePermission ?? 0;
            if (receipts.CaretRequested && framePermission != 0 && encoded.Codec != FrameCodec.Hevc444
                && receipts.ReadCaret?.Invoke() is { } caret)
            {
                flags |= CaretMask;
                BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(headerLength), caret.X);
                BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(headerLength + 2), caret.Y);
                headerLength += PointerSize;
            }
            if (!encoded.MixedText.IsEmpty)
            {
                if (!receipts.MixedTextRequested || encoded.Codec != FrameCodec.Hevc444 || encoded.MixedText.Length > MaximumMixedText)
                    throw new InvalidDataException("Invalid mixed text update.");
                flags |= MixedTextMask;
                BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(headerLength), encoded.MixedText.Length);
                headerLength += sizeof(int);
            }
            var began = Stopwatch.GetTimestamp();
            var sendInterval = previousSend == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(previousSend, began);
            bool measure = receipts.PathTiming.Task.IsCompletedSuccessfully && receipts.TimingRequested &&
                encoded.Codec is FrameCodec.Hevc420 or FrameCodec.H264;
            bool independent = (measure || receipts.Video is not null) && DirectVideo.Independent(encoded);
            if (receipts.TimingRequested)
            {
                // The gap begins at the preceding send. Include that write's duration
                // alongside the current frame's capture and encoder measurements.
                flags |= TimingMask;
                BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(headerLength), encoded.CaptureEncodeTiming);
                BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(headerLength + 4),
                    Tenths(sendInterval));
                BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(headerLength + 6), Tenths(previous.WriteTime));
                header[headerLength + 8] = (byte)rate;
                // Whole Mb/s keep the original timing byte. The high bit
                // marks quarter-Mb/s units for fractional mobile targets.
                header[headerLength + 9] = encoded.TargetMbps % 1 == 0
                    ? (byte)encoded.TargetMbps : (byte)(128 | (int)(encoded.TargetMbps * 4));
                int backlog = previous.PendingFrames ?? 0;
                header[headerLength + 10] = measure && receipts.DeliveryTimingRequested && receipts.WaitReasonRequested
                    ? (byte)(Math.Min(31, backlog) | ((int)receipts.LastRoomExit << 5))
                    : (byte)Math.Min(255, backlog);
                header[headerLength + 11] = (byte)Math.Min(255, previous.ReceiptTime?.TotalMilliseconds ?? 0);
                if (measure && independent) header[headerLength + 8] |= 0x80;
                headerLength += 12;
                if (measure)
                {
                    flags |= PathTimingMask;
                    var timing = receipts.TakeCopyTiming();
                    BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(headerLength), Tenths(receipts.RoomTime));
                    BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(headerLength + 2), Tenths(timing.Copy));
                    BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(headerLength + 4), Tenths(receipts.SwitchTime));
                    BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(headerLength + 6), Tenths(timing.Queue));
                    headerLength += 8;
                    if (receipts.DeliveryTimingRequested)
                    {
                        flags |= DeliveryTimingMask;
                        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(headerLength), Tenths(receipts.AckWaitTime));
                        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(headerLength + 2), Tenths(receipts.WakeTime));
                        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(headerLength + 4), Tenths(receipts.StageTime));
                        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(headerLength + 6), Tenths(timing.Writer));
                        headerLength += 8;
                    }
                }
                if (receipts.ActivityRequested && receipts.SkippedIdle is not null &&
                    encoded.Codec is FrameCodec.Hevc420 or FrameCodec.H264)
                {
                    flags |= ActivityMask;
                    header[headerLength++] = (byte)Math.Round(Math.Min(suppressedMs, sendInterval.TotalMilliseconds));
                    if (receipts.SourceTiming)
                    {
                        BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(headerLength), encoded.SourceCounts);
                        headerLength += 8;
                        if (receipts.WheelTiming) header[headerLength++] = encoded.WheelTarget;
                    }
                }
            }
            suppressedMs = 0;
            lastSkipped = 0;
            receipts.RoomTime = receipts.SwitchTime = TimeSpan.Zero;
            bool stallKey = independent && encoded.Codec == FrameCodec.Hevc420 &&
                receipts.LastRoomExit == VideoReceipts.RoomExit.StallProbe;
            receipts.LastRoomExit = default;
            receipts.AckWaitTime = receipts.WakeTime = receipts.StageTime = TimeSpan.Zero;
            previousSend = began;
            if (receipts.Video is not null && receipts.RelayRepairEnabled) flags |= RelayRepairMask;
            BinaryPrimitives.WriteUInt32BigEndian(header, (uint)data.Length | flags);
            BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(4), framePermission);
            using var write = CancellationTokenSource.CreateLinkedTokenSource(stop);
            write.CancelAfter(TimeSpan.FromSeconds(4));
            lastConfirmation = 0;
            uint pending = receipts.Sending(began, encoded.Codec, stallKey);
            bool split = false;
            TimeSpan paced = TimeSpan.Zero;
            if (receipts.Video is { } udp)
            {
                if (encoded.Scroll || !encoded.MixedText.IsEmpty || encoded.Codec == FrameCodec.Hevc444)
                    throw new InvalidDataException("Unexpected desktop-only format on the phone stream.");
                bool scrolling = (encoded.SourceCounts >> 63) != 0 && now - beforeRoom < interval / 2;
                // A desktop painting every 31 ms is still in motion. Keep
                // the pacer's delivery history across those slots, without
                // granting extra byte credit for the missing refreshes.
                bool slowScroll = scrolling && rate == 120 && !resuming && previous.Scrolling &&
                    previous.TimelyMobileFeedback && sendInterval.TotalMilliseconds <= 50;
                paced = await udp.SendAsync(header.AsMemory(0, headerLength), data, rate, write.Token, waitForFrame,
                    pending, encoded.TargetMbps, independent, hevc: encoded.Codec == FrameCodec.Hevc420,
                    recentProgress: receipts.RecentProgress, returning: resuming, stallKey: stallKey,
                    fastScroll: scrolling && previous.FastFeedback && !resuming && sendInterval.TotalMilliseconds <= 50,
                    submitScrollFrame: scrolling ? receipts.SubmitScrollFrame : null,
                    afterStall: !resuming && now - beforeRoom >= interval / 2 && sendInterval.TotalMilliseconds >= 50,
                    previous: slowScroll || (now - beforeRoom < interval / 2 && sendInterval.TotalMilliseconds <= 2500.0 / rate)
                        ? previous : default);
                if (returnMarker is not null)
                {
                    await receipts.AcquireWriterAsync(write.Token);
                    long start = Stopwatch.GetTimestamp();
                    try
                    {
                        await tls.WriteAsync(returnMarker, write.Token);
                        receipts.ReturnWritten();
                        receipts.SwitchTime += Stopwatch.GetElapsedTime(start);
                    }
                    finally { receipts.RelayWriter.Release(); }
                }
            }
            else
            {
                await tls.WriteAsync(header.AsMemory(0, headerLength), write.Token);
                // End a large HEVC picture with a fixed TLS write. On the tested
                // Ethernet path a variable final segment sometimes waited for
                // the next frame. Keep the wire format and read deadline intact.
                const int finalWrite = 12_000;
                split = encoded.Codec == FrameCodec.Hevc444 && encoded.MixedText.IsEmpty && data.Length > finalWrite;
                if (split)
                {
                    await tls.WriteAsync(data[..^finalWrite], write.Token);
                    data = data[^finalWrite..];
                }
                await tls.WriteAsync(data, write.Token);
                if (!encoded.MixedText.IsEmpty) await tls.WriteAsync(encoded.MixedText, write.Token);
            }
            lastTargetMbps = encoded.TargetMbps;
            receipts.RecordSize(Math.Max(headerLength + encoded.Data.Length, receipts.Video?.LastPictureBytes ?? 0));
            if (videoDelivery is not null || receipts.TimingRequested)
            {
                previous = receipts.Snapshot(encoded.Codec, Stopwatch.GetElapsedTime(began))
                    with { PacingTime = paced, PictureBytes = encoded.Data.Length, SendInterval = sendInterval,
                           WaitedForRoom = now - beforeRoom >= interval / 2, Scrolling = (encoded.SourceCounts >> 63) != 0,
                           WindowsSurfaces = (byte)(encoded.SourceCounts >> 48) };
                videoDelivery?.Invoke(previous);
            }
            // A queued tail can sit until the next send. Check once during
            // the inter-frame interval, on the same writer. An empty TLS
            // record carries no picture, permission or sequence number.
            if (checkDelivery && split && rate == 60)
            {
                await waitForFrame!(TimeSpan.FromMilliseconds(1), write.Token);
                if (socket.IOControl(tcpInfo, version, info) == info.Length &&
                    BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(28)) != 0)
                    await tls.WriteAsync(ReadOnlyMemory<byte>.Empty, write.Token);
            }
        }
    }

    private static async Task ReceiveInputAsync(SslStream tls, InputGrant? grant, Action? requestJpeg,
        Action<bool>? setHevc444, Action? allowLargeHevc444, VideoReceipts receipts, Action allowPointer, CancellationToken stop,
        Action<bool>? setHevc420, Action<int, int, int, int>? setAndroidVideo)
    {
        var packet = new byte[RemoteInput.WireSize];
        var meter = Stopwatch.StartNew();
        int count = 0, arrivals = 0;
        uint nextRelayCache = 0;
        RemoteInput androidTarget = default;
        try
        {
            while (true)
            {
                int bytes = await tls.ReadAtLeastAsync(packet, packet.Length, throwOnEndOfStream: false, stop);
                if (bytes == 0) return; // The viewer disconnected between complete input records.
                if (bytes != packet.Length) throw new EndOfStreamException("Truncated input record.");
                stop.ThrowIfCancellationRequested();
                var permission = BinaryPrimitives.ReadUInt64BigEndian(packet);
                var input = RemoteInput.Read(packet);
                // Relay video adds a TLS arrival per picture. At 120 Hz those
                // plus 40 decoder receipts and 120 wheel samples exceed 256.
                // Bound arrivals separately and keep the control limit intact.
                if (meter.Elapsed >= TimeSpan.FromSeconds(1)) { count = arrivals = 0; meter.Restart(); }
                bool arrival = input.Kind == InputKind.VideoArrived && permission == 0;
                if ((arrival ? ++arrivals : ++count) > 256)
                    throw new InvalidDataException("The viewer exceeded the session input rate.");
                // Only a consecutive, authenticated pair can change replay.
                // A cache hint never grants credit for a missing reference.
                uint cache = nextRelayCache;
                nextRelayCache = 0;
                if (input.Kind == InputKind.RelayCache)
                {
                    if (permission == 0 && input.IsValid) nextRelayCache = input.ReceivedFrameCount;
                    continue;
                }
                if (input.Kind is InputKind.RequestJpeg or InputKind.PointerOverlay or InputKind.VideoReceived or InputKind.SparseVideo
                    or InputKind.AcceptHevc444 or InputKind.AcceptLargeHevc444 or InputKind.AcceptMixedText
                    or InputKind.AcceptLargeMixedText or InputKind.AcceptScroll or InputKind.RequestH264
                    or InputKind.RequestFrameTiming or InputKind.AcceptHevc420 or InputKind.ResumeRelay or InputKind.AcceptXor12
                    or InputKind.ResumeUdp or InputKind.VideoArrived or InputKind.RelayRepair or InputKind.AcceptRelayWindow
                    or InputKind.AcceptRelayRefresh or InputKind.AcceptPathTiming or InputKind.AcceptDeliveryTiming or InputKind.AcceptWaitReason
                    or InputKind.RetryCandidate1 or InputKind.RetryCandidate2 or InputKind.RetryCandidate3
                    or InputKind.DisplayedFrame or InputKind.LocalCursor or InputKind.TrackCaret or InputKind.AndroidVideo
                    or InputKind.AndroidTarget or InputKind.AcceptActivity or InputKind.RequestStillText)
                {
                    if (permission == 0 && input.IsValid)
                    {
                        if (input.Kind == InputKind.RequestJpeg)
                            requestJpeg?.Invoke();
                        else if (input.Kind == InputKind.PointerOverlay)
                            allowPointer();
                        else if (input.Kind == InputKind.AcceptLargeHevc444)
                            allowLargeHevc444?.Invoke();
                        else if (input.Kind == InputKind.AcceptMixedText)
                            receipts.MixedTextRequested = true;
                        else if (input.Kind == InputKind.AcceptLargeMixedText)
                            receipts.LargeMixedTextRequested = true;
                        else if (input.Kind == InputKind.AcceptScroll)
                            receipts.ScrollRequested = true;
                        else if (input.Kind == InputKind.RequestFrameTiming)
                            receipts.TimingRequested = true;
                        else if (input.Kind == InputKind.AcceptPathTiming)
                            receipts.EnablePathTiming();
                        else if (input.Kind == InputKind.AcceptDeliveryTiming)
                            receipts.DeliveryTimingRequested = true;
                        else if (input.Kind == InputKind.AcceptWaitReason)
                            receipts.WaitReasonRequested = true;
                        else if (input.Kind == InputKind.AcceptActivity)
                            receipts.ActivityRequested = true;
                        else if (input.Kind == InputKind.AcceptXor12)
                            receipts.EnableParity();
                        else if (input.Kind is >= InputKind.RetryCandidate1 and <= InputKind.RetryCandidate3)
                            receipts.Retry?.Candidate(input, receipts.AndroidVideoRequested);
                        else if (input.Kind == InputKind.RelayRepair)
                            receipts.RequestRepair(input.ReceivedFrameCount);
                        else if (input.Kind == InputKind.AcceptRelayWindow)
                            receipts.RelayWindowEnabled = true;
                        else if (input.Kind == InputKind.AcceptRelayRefresh)
                            receipts.RelayRefreshEnabled = true;
                        else if (input.Kind == InputKind.ResumeRelay)
                            receipts.RequestRelay(input.ReceivedFrameCount, cache);
                        else if (input.Kind == InputKind.ResumeUdp)
                            receipts.RequestUdp(input.ReceivedFrameCount);
                        else if (input.Kind == InputKind.VideoArrived)
                            receipts.Received(input.ReceivedFrameCount, direct: true);
                        else if (input.Kind == InputKind.AndroidTarget)
                            androidTarget = input;
                        else if (input.Kind == InputKind.AndroidVideo)
                        {
                            if (setAndroidVideo is null) continue;
                            receipts.AndroidVideoRequested = true;
                            setAndroidVideo(input.A, input.B, androidTarget.A, androidTarget.B);
                            setAndroidVideo = null;
                        }
                        else if (input.Kind is InputKind.AcceptHevc444 or InputKind.AcceptHevc420 or InputKind.RequestH264)
                        {
                            setAndroidVideo = null;
                            setHevc444?.Invoke(input.Kind == InputKind.AcceptHevc444);
                            setHevc420?.Invoke(input.Kind == InputKind.AcceptHevc420);
                            receipts.ChooseCodec();
                        }
                        else if (input.Kind == InputKind.SparseVideo)
                            receipts.SparseVideoRequested = true;
                        else if (input.Kind == InputKind.LocalCursor)
                            grant?.UseLocalCursor(input.A != 0);
                        else if (input.Kind == InputKind.TrackCaret)
                            receipts.CaretRequested = input.A != 0 && grant is { FramePermission: not 0 };
                        else
                        {
                            long sentAt = input.Kind == InputKind.VideoReceived
                                ? receipts.Received(input.ReceivedFrameCount)
                                : receipts.Displayed(input.ReceivedFrameCount, input.Kind == InputKind.RequestStillText);
                            if (sentAt != 0) grant?.AcknowledgeVideo(sentAt);
                        }
                    }
                    continue;
                }
                grant?.Receive(permission, input);
            }
        }
        finally { grant?.Revoke(); }
    }

    private static async Task SendInputAsync(SslStream tls, IAsyncEnumerable<ControlInput>? input, bool supportsHevc444,
        bool supportsLargeHevc444, bool supportsMixedText, bool supportsLargeMixedText,
        bool supportsPointerOverlay, bool supportsScroll, CancellationToken stop)
    {
        var packet = new byte[RemoteInput.WireSize];
        using (var announce = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            announce.CancelAfter(TimeSpan.FromSeconds(4));
            if (supportsPointerOverlay)
            {
                new RemoteInput(InputKind.PointerOverlay).Write(packet, permission: 0);
                await tls.WriteAsync(packet, announce.Token);
            }
            if (supportsHevc444)
            {
                // Publish the size limit before enabling the codec. A 1080p
                // host ignores the extension and sees the original offer.
                if (supportsLargeHevc444)
                {
                    new RemoteInput(InputKind.AcceptLargeHevc444).Write(packet, permission: 0);
                    await tls.WriteAsync(packet, announce.Token);
                }
                if (supportsMixedText)
                {
                    new RemoteInput(InputKind.AcceptMixedText).Write(packet, permission: 0);
                    await tls.WriteAsync(packet, announce.Token);
                    // Older viewers can decode 4K video yet only understand
                    // the original 1080p tile layout. Negotiate separately.
                    if (supportsLargeHevc444 && supportsLargeMixedText)
                    {
                        new RemoteInput(InputKind.AcceptLargeMixedText).Write(packet, permission: 0);
                        await tls.WriteAsync(packet, announce.Token);
                    }
                }
                if (supportsScroll)
                {
                    new RemoteInput(InputKind.AcceptScroll).Write(packet, permission: 0);
                    await tls.WriteAsync(packet, announce.Token);
                }
                new RemoteInput(InputKind.AcceptHevc444).Write(packet, permission: 0);
                await tls.WriteAsync(packet, announce.Token);
            }
        }
        if (input is null)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stop);
            return;
        }

        await foreach (var item in input.WithCancellation(stop).ConfigureAwait(false))
        {
            if (!item.Event.IsValid || item.Event.Kind is InputKind.PointerOverlay or InputKind.AcceptHevc444 or InputKind.AcceptLargeHevc444
                    or InputKind.AcceptMixedText or InputKind.AcceptLargeMixedText or InputKind.AcceptScroll or InputKind.AndroidVideo or InputKind.AndroidTarget
                || (item.Event.Kind is InputKind.RequestJpeg or InputKind.VideoReceived or InputKind.SparseVideo
                        or InputKind.RequestH264 or InputKind.DisplayedFrame or InputKind.LocalCursor or InputKind.RequestStillText
                    ? item.Permission != 0 : item.Permission == 0))
                continue;
            item.Event.Write(packet, item.Permission);
            using var write = CancellationTokenSource.CreateLinkedTokenSource(stop);
            write.CancelAfter(TimeSpan.FromSeconds(4));
            await tls.WriteAsync(packet, write.Token);
        }
    }

    public static async Task ViewAsync(
        IPAddress address, Pairing? pairing, Action approved,
        Func<VideoFrame, ValueTask> frame, CancellationToken stop,
        Action<ViewStage, IPAddress?>? progress = null, IAsyncEnumerable<ControlInput>? input = null,
        Action<ulong>? permissionsChanged = null, Action<uint>? videoReceived = null,
        DeviceAccess? device = null, bool supportsHevc444 = false, Action<uint, ReadOnlyMemory<byte>>? unchanged = null,
        bool supportsLargeHevc444 = false, bool supportsMixedText = false, bool supportsLargeMixedText = false,
        bool supportsPointerOverlay = true, bool supportsScroll = false, NearbyPairing? nearby = null)
    {
        if (!LanAddress.IsPrivate(address))
            throw new FormatException("The host must have a private IPv4 address.");
        var fingerprint = pairing?.Fingerprint ?? device?.PeerFingerprint;
        if (nearby is null ? fingerprint?.Length != 32
            : pairing is not null || device is not { PeerFingerprint: null, RememberPeer: not null })
            throw new InvalidOperationException("A pairing code or paired host is required.");
        using var client = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(stop);
        handshake.CancelAfter(TimeSpan.FromSeconds(7));
        await client.ConnectAsync(address, Port, handshake.Token);
        var local = ((IPEndPoint)client.Client.LocalEndPoint!).Address;
        if (nearby is not null && !NearbyPairing.SameNetwork(local, address, nearby.PrefixLength))
            throw new InvalidOperationException("Nearby pairing needs both PCs on the same network.");
        progress?.Invoke(ViewStage.Securing, local);
        using var tls = new SslStream(client.GetStream(), leaveInnerStreamOpen: false,
            (_, certificate, _, _) => MatchesCertificate(certificate, fingerprint));
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions {
            TargetHost = address.ToString(), EnabledSslProtocols = Protocols, AllowRenegotiation = false,
            AllowTlsResume = device is null, CertificateChainPolicy = PinnedChainPolicy(),
            ClientCertificates = device is null ? null : new X509CertificateCollection { device.Identity },
            LocalCertificateSelectionCallback = device is null ? null : (_, _, _, _, _) => device.Identity
        }, handshake.Token);
        if (device is not null && !tls.IsMutuallyAuthenticated)
            throw new AuthenticationException("The host did not request the viewer's device identity.");
        progress?.Invoke(ViewStage.Pairing, local);

        var hello = new byte[pairing is null ? 4 : 20];
        (nearby is not null ? NearbyPairing.Version : device is null ? Version : DeviceVersion).CopyTo(hello);
        pairing?.Token.CopyTo(hello, 4);
        try { await tls.WriteAsync(hello, handshake.Token); }
        finally
        {
            CryptographicOperations.ZeroMemory(hello);
            pairing?.Dispose();
        }

        using var decision = CancellationTokenSource.CreateLinkedTokenSource(stop);
        if (nearby is not null)
        {
            string number = await NearbyPairing.ComparisonAsync(tls, handshake.Token);
            decision.CancelAfter(TimeSpan.FromSeconds(60));
            if (!await nearby.ConfirmAsync(tls, address, number, decision.Token))
                throw new InvalidOperationException("Pairing cancelled. Nothing was saved.");
            fingerprint = tls.RemoteCertificate!.GetCertHash(HashAlgorithmName.SHA256);
        }
        decision.CancelAfter(TimeSpan.FromSeconds(35));
        var answer = new byte[1];
        await tls.ReadExactlyAsync(answer, decision.Token);
        if (answer[0] != 1)
            throw new InvalidOperationException("The host declined the request.");
        if ((pairing is not null || nearby is not null) && device?.RememberPeer is { } remember)
            remember(fingerprint!);
        progress?.Invoke(ViewStage.Streaming, local);
        approved();
        await RunDuplexAsync(token => ReceiveFramesAsync(tls, frame, permissionsChanged, videoReceived, unchanged,
                supportsHevc444 && supportsMixedText, supportsHevc444 && supportsScroll, token),
            token => SendInputAsync(tls, input, supportsHevc444, supportsLargeHevc444, supportsMixedText,
                supportsLargeMixedText, supportsPointerOverlay, supportsScroll, token), stop);
    }

    private static async Task ReceiveFramesAsync(SslStream tls, Func<VideoFrame, ValueTask> frame,
        Action<ulong>? permissionsChanged, Action<uint>? videoReceived, Action<uint, ReadOnlyMemory<byte>>? unchanged,
        bool supportsMixedText, bool supportsScroll, CancellationToken stop)
    {
        var header = new byte[HeaderSize];
        var pointerBytes = new byte[PointerSize];
        byte[]? mixedText = null;
        ulong permission = 0;
        uint received = 0;
        bool haveDesktop = false;
        var buffer = new byte[MaximumFrame];
        while (true)
        {
            using var read = CancellationTokenSource.CreateLinkedTokenSource(stop);
            read.CancelAfter(TimeSpan.FromSeconds(6));
            await tls.ReadExactlyAsync(header, read.Token);
            var descriptor = BinaryPrimitives.ReadUInt32BigEndian(header);
            if ((descriptor & Unchanged) != 0)
            {
                uint detailSize = descriptor & ~Unchanged;
                if (detailSize > MaximumStillText) throw new InvalidDataException("Invalid still text size.");
                await tls.ReadExactlyAsync(pointerBytes, read.Token);
                if (unchanged is null || received == 0 || BinaryPrimitives.ReadUInt32BigEndian(pointerBytes) != received)
                    throw new InvalidDataException("The host confirmed an unknown picture.");
                UpdatePermission();
                var detail = buffer.AsMemory(0, (int)detailSize);
                if (!detail.IsEmpty) await tls.ReadExactlyAsync(detail, read.Token);
                unchanged(received, detail);
                continue;
            }
            var codec = (descriptor & (H264Mask | Hevc444Mask)) switch {
                H264Mask => FrameCodec.H264, Hevc444Mask => FrameCodec.Hevc444, 0 => FrameCodec.Jpeg,
                _ => throw new InvalidDataException("Invalid video codec flags.")
            };
            var length = (int)(descriptor & ~(H264Mask | PointerMask | Hevc444Mask | MixedTextMask | ScrollMask));
            bool scroll = (descriptor & ScrollMask) != 0;
            if (scroll && (!supportsScroll || !haveDesktop || codec != FrameCodec.Hevc444 ||
                (descriptor & MixedTextMask) != 0 || length > MaximumScroll))
                throw new InvalidDataException("Unexpected scroll frame.");
            if (length is <= 0 or > MaximumFrame)
                throw new InvalidDataException("The host sent an invalid frame size.");
            FramePointer? pointer = null;
            if ((descriptor & PointerMask) != 0)
            {
                await tls.ReadExactlyAsync(pointerBytes, read.Token);
                pointer = new FramePointer(BinaryPrimitives.ReadUInt16BigEndian(pointerBytes),
                    BinaryPrimitives.ReadUInt16BigEndian(pointerBytes.AsSpan(2)));
            }
            Memory<byte> extra = default;
            if ((descriptor & MixedTextMask) != 0)
            {
                if (!supportsMixedText || codec != FrameCodec.Hevc444)
                    throw new InvalidDataException("Unexpected mixed text update.");
                await tls.ReadExactlyAsync(pointerBytes, read.Token);
                int bytes = BinaryPrimitives.ReadInt32BigEndian(pointerBytes);
                if (bytes is <= 0 or > MaximumMixedText)
                    throw new InvalidDataException("Invalid mixed text size.");
                mixedText ??= new byte[MaximumMixedText];
                extra = mixedText.AsMemory(0, bytes);
            }
            await tls.ReadExactlyAsync(buffer.AsMemory(0, length), read.Token);
            if (!extra.IsEmpty) await tls.ReadExactlyAsync(extra, read.Token);
            UpdatePermission();
            ++received;
            await frame(new VideoFrame(codec, buffer.AsMemory(0, length), pointer)
                { MixedText = extra, Scroll = scroll, Revision = received });
            haveDesktop = codec == FrameCodec.Hevc444 && extra.IsEmpty;
            videoReceived?.Invoke(received);
        }

        void UpdatePermission()
        {
            var next = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(4));
            if (next != permission)
            {
                permission = next;
                permissionsChanged?.Invoke(permission);
            }
        }
    }

    private static X509ChainPolicy PinnedChainPolicy() => new() {
        DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck
    };

    private static bool MatchesCertificate(X509Certificate? certificate, byte[]? fingerprint)
    {
        if (certificate is null) return false;
        using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        var now = DateTime.UtcNow;
        return leaf.NotBefore.ToUniversalTime() <= now && now <= leaf.NotAfter.ToUniversalTime()
            && (fingerprint is null || CryptographicOperations.FixedTimeEquals(leaf.GetCertHash(HashAlgorithmName.SHA256), fingerprint));
    }
}
