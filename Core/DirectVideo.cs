using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace Arcsec;

// One direct video connection. Pairing, candidate exchange and input control
// stay on TLS. Each direction uses a separate random key for this session.
internal sealed class DirectVideo : IDisposable
{
    private const int Header = 12, Tag = 16;
    private readonly int Packet, Payload;
    public const int Window = 24;
    public const int RepairWindow = 6;
    internal const int LowRateBurstBytes = 40 * 1024;
    private readonly UdpClient socket;
    internal bool VerifiedLocal { get; init; }
    private readonly AesGcm cipher;
    private const int StripeSize = 12;
    public volatile bool ForwardErrorCorrection;
    public volatile bool PathTiming;
    private int sharedPause;
    internal bool TakeSharedPause() => Interlocked.Exchange(ref sharedPause, 0) != 0;
    public volatile Action<uint>? RelayHint;
    public volatile Action<uint, bool>? RecoveryHint;
    public volatile Action<uint>? RepeatedArrival;
    public volatile Action<uint>? ReturnHint;
    internal const uint RefreshRequest = uint.MaxValue - 2, BufferedPicture = uint.MaxValue - 3;
    internal const uint ReturnRequest = uint.MaxValue - 4;
    internal const uint HandoffRepair = uint.MaxValue - 5;
    private readonly byte[] parity, parityPacket;
    private readonly Picture?[] history = new Picture?[Window];
    private volatile uint last, lastIndependent;
    private volatile uint arrival, protectThrough, gapThrough;
    private uint firstCopy, lastCopy;
    private int parityCredit, spareBytes;
    // The UDP repair reader can write while the frame writer is pacing.
    // Charge each successful send once, including any tagged TLS backup.
    private int wireBytes;
    internal int LastPictureBytes => history[last % Window]?.WireBytes ?? 0;
    internal int TakeWireBytes() => Interlocked.Exchange(ref wireBytes, 0);
    private volatile bool failed;
    // Frozen while on the relay. A later authenticated UDP picture must
    // belong to a new direct leg, even if TLS hasn't delivered its marker.
    private volatile uint suspendedAfter;
    private Picture? handoffHead;
    private long suspendedAt;
    internal uint SuspendedAfter => suspendedAfter;

    internal DirectVideo(UdpClient socket, ReadOnlySpan<byte> key, bool iroh = false)
    {
        this.socket = socket;
        Packet = iroh ? 1120 : 1200;
        Payload = Packet - Header - Tag;
        parity = new byte[Payload];
        parityPacket = new byte[Packet];
        cipher = new AesGcm(key, Tag);
    }

    internal static IPEndPoint Endpoint(ReadOnlySpan<byte> bytes) =>
        new(new IPAddress(bytes[..4]), BinaryPrimitives.ReadUInt16BigEndian(bytes[4..]));

    internal static bool IsPublic(IPEndPoint ep)
    {
        var b = ep.Address.GetAddressBytes();
        return ep.Port > 1023 && b.Length == 4 && b[0] is > 0 and < 224 and not 127 &&
            !LanAddress.IsPrivate(ep.Address) && !(b[0] == 169 && b[1] == 254) &&
            !(b[0] == 100 && b[1] is >= 64 and <= 127) && !(b[0] == 198 && b[1] is 18 or 19);
    }

    private static void Put(Span<byte> data, IPEndPoint ep)
    {
        ep.Address.TryWriteBytes(data, out _);
        BinaryPrimitives.WriteUInt16BigEndian(data[4..], (ushort)ep.Port);
    }

    internal static async Task<DirectVideo?> NegotiateAsync(Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> write, UdpClient socket,
        byte[] feedbackKey, IPEndPoint? mapped, IPEndPoint peer, IPEndPoint? localPeer, CancellationToken stop, bool detailed,
        bool tryIrohNext = false)
    {
        var offer = new byte[76];
        bool iroh = mapped is null;
        if (mapped is not null) Put(offer, mapped);
        else offer[5] = 3; // Transport marker only. Never exchange loopback ports.
        // A local candidate is useful on routers with no NAT loopback. Never
        // probe a private address supplied by a peer on a different network.
        if (mapped is not null && localPeer is not null && !LanAddress.IsPrivate(mapped.Address) && mapped.Address.Equals(peer.Address) &&
            localPeer.Port > 1023 && LanAddress.IsPrivate(localPeer.Address))
        {
            try
            {
                using var route = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                route.Connect(peer);
                var local = ((IPEndPoint)route.LocalEndPoint!).Address;
                if (LanAddress.IsPrivate(local) && NearbyPairing.SameNetwork(local, localPeer.Address, 24))
                    Put(offer.AsSpan(6), new IPEndPoint(local, ((IPEndPoint)socket.Client.LocalEndPoint!).Port));
            }
            catch (SocketException) { } // Public candidates can still work.
        }
        feedbackKey.CopyTo(offer, 12);
        RandomNumberGenerator.Fill(offer.AsSpan(44));
        try
        {
            await write(offer, stop);
            byte verdict = 0;
            try
            {
                socket.Client.SendBufferSize = 1024 * 1024;
                bool shared = Endpoint(offer.AsSpan(6)).Port != 0;
                if (shared)
                    verdict = await CheckAsync(socket, localPeer!, feedbackKey, 2, stop, quick: tryIrohNext);
                // With an authenticated iroh alternative, do not spend a
                // second public NAT loopback timeout on the same router.
                if (verdict != 2 && !(shared && tryIrohNext))
                    verdict = await CheckAsync(socket, peer, feedbackKey, iroh ? (byte)3 : (byte)1, stop);
            }
            catch (SocketException) { verdict = 0x88; }
            bool success = verdict is 1 or 2 or 3;
            await write(new byte[] { success || detailed ? verdict : (byte)0 }, stop);
            // A saved LAN session checks its bound private peer as route 1.
            // Only route 2 proves a private candidate in an Internet session.
            return success ? new DirectVideo(socket, offer.AsSpan(44), iroh) {
                VerifiedLocal = verdict == 2 || (verdict == 1 && LanAddress.IsPrivate(peer.Address))
            } : null;
        }
        finally { CryptographicOperations.ZeroMemory(offer); }
    }

    // Only a valid reply from the challenged endpoint can start video.
    // A signed knock alone never authorizes a destination.
    private static async Task<byte> CheckAsync(UdpClient socket, IPEndPoint peer, byte[] key, byte route, CancellationToken stop,
        bool quick = false)
    {
        byte[] challenge = new byte[48];
        byte[] knock = new byte[36];
        HMACSHA256.HashData(key, knock.AsSpan(0, 4), knock.AsSpan(4));
        // High bit marks a failed check for media/1 viewers. Record what
        // actually reached the PC without logging addresses or key material.
        byte failure = 0x80;
        byte[] expected = new byte[49];
        expected[0] = 1;
        void NewChallenge()
        {
            RandomNumberGenerator.Fill(challenge.AsSpan(0, 16));
            HMACSHA256.HashData(key, challenge.AsSpan(0, 16), challenge.AsSpan(16));
            challenge.AsSpan(0, 16).CopyTo(expected.AsSpan(1));
            HMACSHA256.HashData(key, expected.AsSpan(0, 17), expected.AsSpan(17));
        }
        NewChallenge();
        for (int attempt = 0; attempt < (quick ? 3 : 5); attempt++)
        {
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timer.CancelAfter(quick ? 50 : 140);
            try
            {
                await socket.SendAsync(challenge, peer, timer.Token);
                while (true)
                {
                    var reply = await socket.ReceiveAsync(timer.Token);
                    var source = reply.RemoteEndPoint;
                    bool same = peer.Equals(source);
                    if (same && CryptographicOperations.FixedTimeEquals(reply.Buffer, expected))
                    {
                        socket.Connect(peer);
                        return route;
                    }
                    if (!CryptographicOperations.FixedTimeEquals(reply.Buffer, knock)) { failure |= 4; continue; }
                    bool first = (failure & 1) == 0;
                    failure |= 1;
                    // Carrier NAT can use a different public address or port
                    // for this peer than STUN. Learn once from a signed knock,
                    // and prove the new return path with a fresh challenge.
                    if (!same)
                    {
                        if (route != 1 || (failure & 2) != 0 || !IsPublic(peer) || !IsPublic(source)) continue;
                        failure |= 2;
                        peer = source;
                        NewChallenge();
                    }
                    else if (!first) continue;
                    // The initial challenge may have preceded the NAT opening.
                    await socket.SendAsync(challenge, peer, timer.Token);
                }
            }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
            catch (SocketException) { failure |= 8; }
        }
        return failure;
    }

    private sealed class Picture(uint number, int length, int packet, int payload)
    {
        public readonly uint Number = number;
        public volatile bool Buffered;
        public int WireBytes;
        public readonly byte[] Plain = new byte[length];
        public readonly byte[] Sealed = new byte[length + (Header + Tag) * ((length + payload - 1) / payload)];
        public readonly byte[] Repairs = new byte[(length + payload - 1) / payload];
        public ReadOnlyMemory<byte> Fragment(int i) =>
            Sealed.AsMemory(i * packet, Math.Min(packet, Sealed.Length - i * packet));
    }

    // Only the sender changes this credit. Debit the entire previous picture
    // (including parity and repairs), even if it was sent at a faster pace.
    // A delayed receipt, an idle stream or a growing queue cancels the credit.
    internal (int Credit, bool Timely) RefreshCredit(VideoDelivery previous, int fps, double targetMbps, uint pending)
    {
        if (previous.Codec != FrameCodec.Hevc420 || !previous.DirectMedia || fps < 50 ||
            targetMbps < 1 || previous.ReceiptNumber < fps ||
            previous.WireBytes <= 0 || previous.WaitedForRoom || pending > 4 ||
            last < protectThrough || last < gapThrough ||
            previous.BaselineReceiptTime is not { } baseline ||
            previous.LatestReceiptTime is not { } latest || previous.ReceiptTime is not { } average ||
            (latest - baseline).TotalMilliseconds >= VideoAdaptation.RisingDelayMs ||
            (average - baseline).TotalMilliseconds >= VideoAdaptation.RisingDelayMs)
        {
            spareBytes = 0;
            return (0, false);
        }

        int budget = (int)(targetMbps * 125_000 / fps);
        spareBytes = Math.Clamp(spareBytes + budget - previous.WireBytes, 0, 4 * budget);
        return (spareBytes, true);
    }

    internal struct PacketPacer
    {
        private long spacing;
        private readonly long drainingSpacing;
        private readonly bool catchUp;
        private long due;

        internal PacketPacer(int packets, int fps, bool opening = false, int wireBytes = 0, double targetMbps = 0,
            bool independent = false, bool warmingUp = false, int credit = 0, bool drainingHevc = false,
            bool returningHevc = false, bool steadyHevc = false, bool recoveredHevc = false, bool stallKey = false,
            bool fastScroll = false, bool localVideo = false, bool queueGrowing = false, bool slowSource = false)
        {
            const long maxSpan = 80 * TimeSpan.TicksPerMillisecond;
            int intervals = Math.Max(1, packets - 1);
            long span = opening && packets > 32 ? maxSpan : TimeSpan.TicksPerSecond * 2 / 5 / fps;
            // A 5 ms encode plus the normal 3.33 ms packet train already
            // fills a 120 Hz slot. Leave room for WGC and socket overhead
            // on a drained LAN. Keep full shaping for oversized changes.
            if (localVideo && queueGrowing && !opening)
            {
                // Keep sending, but spread the train over 60% of the slot
                // and don't use earlier fast feedback to compress this burst.
                span = TimeSpan.TicksPerSecond * 3 / 5 / fps;
                fastScroll = steadyHevc = recoveredHevc = false;
            }
            else if (localVideo && fastScroll && fps == 120 && !opening && !warmingUp && !independent &&
                !returningHevc && targetMbps >= VideoAdaptation.InitialBitrateMbps &&
                wireBytes * 8.0 * fps <= targetMbps * 1_000_000)
                span = TimeSpan.TicksPerSecond / (4 * fps);
            spacing = Math.Min(500 * TimeSpan.TicksPerMicrosecond, span / intervals);
            bool steadyMotion = steadyHevc && fps >= 50 && targetMbps > 2 && !independent && !opening && !warmingUp;
            bool recovered = recoveredHevc && fps >= 50 && targetMbps >= 2 && !warmingUp && !opening &&
                wireBytes is > 0 and <= 32 * 1024;
            catchUp = (steadyMotion && packets is >= 3 and <= 24) || recovered;
            // A capture jump can make a predictive picture larger than an IDR.
            // Pace the encrypted excess (including parity) beyond one frame's
            // budget. Bound the wait since this writer also sends the next frame.
            if (wireBytes > 0 && targetMbps > 0)
            {
                long wireTime = (long)(wireBytes * 8.0 * TimeSpan.TicksPerMicrosecond / targetMbps);
                long period = TimeSpan.TicksPerSecond / fps;
                if (!opening && (independent || wireTime > period))
                {
                    // Add only the excess to the normal packet spacing. A
                    // small frame crossing the budget should not jump to 40% of a period.
                    long shaped = independent ? wireTime : spacing * intervals + wireTime - period;
                    // A periodic HEVC refresh and its large predictive successor
                    // share the same savings. Keep at least 40% of wire time
                    // (2.5x target) and never accelerate ordinary small pictures.
                    if (credit > 0 && shaped > period)
                    {
                        long saved = (long)(credit * 8.0 * TimeSpan.TicksPerMicrosecond / targetMbps);
                        shaped = Math.Max(Math.Max(period, wireTime * 2 / 5), shaped - saved);
                    }
                    // A slow write delays the next capture and makes the next
                    // picture larger. On a draining low-rate route, aim for
                    // one period and cap a recoverable burst at two.
                    // A temporary 45 fps cap can coincide with a drained
                    // low-rate queue. Keep that first write under two periods.
                    bool lowRateRecovery = recoveredHevc && fps >= 45 && targetMbps is >= 1 and < 2 &&
                        wireBytes <= LowRateBurstBytes && !warmingUp;
                    bool canRepace = !warmingUp && !returningHevc && targetMbps >= 2 && wireBytes <= LowRateBurstBytes;
                    if (lowRateRecovery || ((drainingHevc || canRepace) && fps >= 50 && targetMbps <= VideoAdaptation.InternetBitrateMbps))
                    {
                        long limit = targetMbps is >= 1 and < 2 && wireBytes <= LowRateBurstBytes
                            ? Math.Clamp(wireTime * 2 / 5, period, 2 * period)
                            : Math.Max(2 * period, wireTime * 2 / 5);
                        if (lowRateRecovery || drainingHevc) shaped = Math.Min(shaped, limit);
                        else drainingSpacing = limit / intervals;
                    }
                    // The first IDR after successful UDP probes has no new
                    // receipts yet. Spread it across up to three periods
                    // instead of spending the full 80 ms on a small restart.
                    else if (returningHevc && independent && fps >= 50 && targetMbps is >= 1 and <= 2 &&
                        wireBytes <= 24_000)
                        shaped = Math.Min(shaped, 3 * period);
                    // During a rate increase, successive motion pictures can
                    // exhaust savings even while the receiver keeps up. Leave
                    // a third of the period for capture and encode when possible.
                    // At 30 source updates/s a funded picture can occupy four
                    // 120 Hz slots. Leave time to encode the next WGC update.
                    if (steadyMotion && wireTime <= (slowSource ? 4 : 3) * period)
                        shaped = Math.Min(shaped, Math.Max(period * 2 / 3, wireTime * 2 / 5));
                    // The first picture after a drained stall can be a large
                    // motion delta or an IDR. Keep it spread across at least
                    // a third of its wire time without adding a two-frame wait.
                    if (recovered)
                        shaped = Math.Min(shaped, Math.Max(period, wireTime / 3));
                    // A sharp change in text can exceed the average bitrate
                    // by several frames. On a drained, low-RTT swipe, let
                    // that delta use one slot or the full 4K wire budget.
                    if (fastScroll && !independent && !warmingUp && !returningHevc)
                    {
                        long burst = (long)wireBytes * 8 * TimeSpan.TicksPerMicrosecond / VideoAdaptation.MaximumBitrateMbps;
                        shaped = Math.Min(shaped, Math.Max(period, burst));
                    }
                    // A stall probe precedes fresh feedback. Limit acceleration
                    // to 1.5x for small keys and retain two periods of spacing
                    // whenever the normal write would take that long.
                    if (stallKey && independent && fps >= 50 && targetMbps is >= 2 and <= 5 &&
                        wireBytes <= 32 * 1024)
                        shaped = Math.Min(shaped, Math.Max(2 * period, wireTime * 2 / 3));
                    spacing = Math.Max(spacing, Math.Min(maxSpan, shaped) / intervals);
                }
                // Spread early packets before feedback settles. Keep the
                // higher existing spacing for pictures already over budget.
                if (warmingUp)
                {
                    long ramp = Math.Min(wireTime / 2, opening ? period * 2 : period / 2);
                    spacing = Math.Max(spacing, ramp / intervals);
                }
            }
        }

        internal bool CanDrain => drainingSpacing > 0 && spacing > drainingSpacing;

        internal TimeSpan NextDelay(TimeSpan elapsed, bool draining = false)
        {
            if (draining && CanDrain)
            {
                // Apply the new spacing only to unsent packets. Never try to
                // catch up to a faster schedule retroactively.
                spacing = drainingSpacing;
                due = elapsed.Ticks;
            }
            // Deduct time already spent sending. Rebase after a long stall
            // rather than dumping all the overdue packets onto the network.
            due += spacing;
            if (catchUp)
            {
                // Carry at most one packet of lateness forward. Keep even
                // catch-up packets separated after a late timer wake.
                due = Math.Max(due, elapsed.Ticks - spacing);
                return TimeSpan.FromTicks(Math.Max(spacing / 2, due - elapsed.Ticks));
            }
            if (elapsed.Ticks - due >= TimeSpan.TicksPerMillisecond) due = elapsed.Ticks;
            // A late wake otherwise creates pairs of back-to-back packets.
            // Don't impose a per-packet floor on a large refresh picture.
            long floor = spacing >= 150 * TimeSpan.TicksPerMicrosecond ?
                Math.Min(spacing / 3, 100 * TimeSpan.TicksPerMicrosecond) : 0;
            return TimeSpan.FromTicks(Math.Max(floor, due - elapsed.Ticks));
        }
    }

    // Negative indices (~stripe) give parity an independent, authenticated nonce
    // space. Never reseal a repair or include parity in the TLS replay record.
    private void Seal(Picture frame, int index, ReadOnlySpan<byte> source, Span<byte> dest)
    {
        BinaryPrimitives.WriteUInt32BigEndian(dest, frame.Number);
        BinaryPrimitives.WriteInt32BigEndian(dest[4..], frame.Plain.Length);
        BinaryPrimitives.WriteInt32BigEndian(dest[8..], index);
        cipher.Encrypt(dest[..Header], source, dest.Slice(Header, source.Length), dest[^Tag..], dest[..Header]);
    }

    private ReadOnlyMemory<byte> ParityPacket(Picture frame, int stripe, int stripes)
    {
        // Adjacent losses land in different stripes on larger pictures.
        // The short final fragment contributes zeroes beyond its actual length.
        Array.Clear(parity);
        for (int i = stripe; i < frame.Repairs.Length; i += stripes)
        {
            int offset = i * Payload, n = Math.Min(Payload, frame.Plain.Length - offset);
            for (int j = 0; j < n; ++j) parity[j] ^= frame.Plain[offset + j];
        }
        Seal(frame, ~stripe, parity, parityPacket);
        return parityPacket;
    }

    public async ValueTask<TimeSpan> SendAsync(ReadOnlyMemory<byte> header, ReadOnlyMemory<byte> data, int fps, CancellationToken stop,
        Func<TimeSpan, CancellationToken, ValueTask>? waitForFrame = null, uint pending = 0,
        double targetMbps = 0, bool independent = false, bool hevc = false, VideoDelivery previous = default,
        bool recentProgress = false, bool returning = false, bool afterStall = false, bool stallKey = false,
        Action? submitScrollFrame = null, bool fastScroll = false)
    {
        uint id = checked(++last);
        if (independent) lastIndependent = id;
        var frame = new Picture(id, header.Length + data.Length, Packet, Payload);
        header.CopyTo(frame.Plain);
        data.CopyTo(frame.Plain.AsMemory(header.Length));
        // Unique 96-bit nonce = sequence, total record length, fragment index.
        // All three fields are authenticated. Repairs reuse the sealed bytes.
        for (int i = 0, offset = 0; offset < frame.Plain.Length; i++, offset += Payload)
        {
            int n = Math.Min(Payload, frame.Plain.Length - offset);
            var dest = frame.Sealed.AsSpan(i * Packet, Header + n + Tag);
            Seal(frame, i, frame.Plain.AsSpan(offset, n), dest);
        }
        Volatile.Write(ref history[id % Window], frame);
        if (failed) return TimeSpan.Zero;
        TimeSpan paced = TimeSpan.Zero;
        try
        {
            int parts = frame.Repairs.Length;
            int stripes = ParityStripes(id, parts, frame.Sealed.Length, fps, targetMbps, pending, independent, hevc);
            frame.WireBytes = frame.Sealed.Length + stripes * Packet;
            var (credit, timely) = hevc ? RefreshCredit(previous, fps, targetMbps, pending) : default;
            // At low rates several tiny pictures can still be in flight
            // when motion resumes. Price the actual group, including this
            // picture and parity, before shortening a long packet train.
            bool draining = hevc && recentProgress && id > fps &&
                (pending <= 4 || (fps >= 50 && targetMbps is >= 1 and < 2 && pending <= 9 &&
                    !independent && frame.WireBytes <= 12_000 &&
                    FitsWireBudget(id - pending - 1, (int)(targetMbps * 125 * 220))));
            // The first cumulative ACKs can clear the entire opening window
            // before they qualify for steady RTT measurements.
            if (hevc && afterStall && id > 1 && id <= fps && pending == 0 && arrival == id - 1 &&
                targetMbps >= 2 && frame.WireBytes <= LowRateBurstBytes)
                draining = true;
            var pacer = new PacketPacer(parts + stripes, fps, opening: id == 1,
                wireBytes: frame.WireBytes, targetMbps: targetMbps, independent: independent,
                warmingUp: hevc && fps >= 50 && id <= fps, credit: credit,
                drainingHevc: draining, stallKey: stallKey, localVideo: VerifiedLocal,
                queueGrowing: hevc && fps > 60 && (pending >= 5 || previous.LocalQueueGrowing || previous.SharedPause),
                fastScroll: fastScroll && hevc && fps == 120 && recentProgress && pending <= 2 &&
                    id > protectThrough && id > gapThrough,
                returningHevc: hevc && returning && pending == 0, steadyHevc: timely && recentProgress,
                slowSource: fps == 120 && previous.WindowsSurfaces == 1 && previous.TimelyMobileFeedback &&
                    previous.SendInterval.TotalMilliseconds is >= 25 and <= 50 && previous.Scrolling,
                recoveredHevc: hevc && afterStall && recentProgress &&
                    (pending == 0 || (targetMbps >= 2 && pending <= 2)));
            var spinLimit = TimeSpan.FromMicroseconds(260);
            uint through = id - 1 - pending;
            long started = Stopwatch.GetTimestamp();
            for (int i = 0; i < parts + stripes; ++i)
            {
                if (i > 0)
                {
                    var elapsed = Stopwatch.GetElapsedTime(started);
                    // A large picture may outlast the feedback pause that
                    // selected its slow pace. Recheck on a new UDP ACK only.
                    if (hevc && pacer.CanDrain && arrival > through)
                    {
                        through = arrival;
                        draining = id - through is >= 1 and <= 5 && id > protectThrough && id > gapThrough &&
                            FitsWireBudget(through, (int)(targetMbps * 125 * 220));
                    }
                    var delay = pacer.NextDelay(elapsed, draining);
                    // At 4K the last packet gap is often only 80 us. On a
                    // drained LAN try the next ready surface while sending
                    // parity, after every data fragment is already on its way.
                    bool parityTail = i >= parts && VerifiedLocal && fastScroll && pending <= 2;
                    if (submitScrollFrame != null && i == parts + stripes - 1 && fps == 120 &&
                        hevc && !independent && !returning && recentProgress && pending <= 5 &&
                        (parityTail || delay.TotalMilliseconds >= (fastScroll ? .3 : .5)) && delay.TotalMilliseconds <= 5)
                    {
                        var due = elapsed + delay;
                        submitScrollFrame();
                        elapsed = Stopwatch.GetElapsedTime(started);
                        delay = due > elapsed ? due - elapsed : TimeSpan.Zero;
                    }
                    if (waitForFrame is not null && delay > spinLimit)
                        await waitForFrame(delay, stop);
                    else if (delay > TimeSpan.Zero)
                    {
                        // A Windows timer tick can otherwise combine several packets.
                        // Finish only the short remainder against the same deadline.
                        var deadline = elapsed + delay;
                        while (Stopwatch.GetElapsedTime(started) < deadline) Thread.SpinWait(8);
                    }
                    // Only discount the intentional part of each wait. Late
                    // wakeups and socket stalls must still reach adaptation.
                    var waited = Stopwatch.GetElapsedTime(started) - elapsed;
                    // A late timer can cost a full refresh on every remaining
                    // fragment. Keep the same spacing, but finish sub-ms waits
                    // locally for this small picture only.
                    if (parts + stripes <= StripeSize && waited - delay >= TimeSpan.FromMilliseconds(2))
                        spinLimit = TimeSpan.FromMilliseconds(1);
                    paced += waited < delay ? waited : delay;
                }
                var packet = i < parts ? frame.Fragment(i) : ParityPacket(frame, i - parts, stripes);
                await socket.SendAsync(packet, stop);
                Interlocked.Add(ref wireBytes, packet.Length);
            }
        }
        catch (SocketException) { failed = true; } // Viewer requests the first missing record on TLS.
        return paced;
    }

    // Keep parity on startup, independent refreshes and multi-stripe pictures.
    // A lost fragment on a small reference can block a whole send window.
    // During trouble, reserve the next parity credit for these pictures.
    internal int ParityStripes(uint id, int parts, int bytes, int fps, double targetMbps, uint pending, bool independent,
        bool hevc = false)
    {
        if (!ForwardErrorCorrection || parts == 1) return 0;
        int budget = targetMbps > 0 ? Math.Min(bytes, (int)(targetMbps * 125_000 / fps)) : bytes;
        bool constrained = pending >= 6 || targetMbps is > 0 and <= VideoAdaptation.MinimumBitrateMbps;
        bool prioritize = targetMbps is > 0 and <= VideoAdaptation.InternetBitrateMbps &&
            (pending >= (targetMbps <= 2 ? 4u : 6u) || id <= protectThrough || id <= gapThrough);
        bool small = parts <= 5;
        // Medium HEVC references can block several complete successors before
        // loss feedback reaches us. Spend saved credit even on a clear route.
        bool medium = hevc && parts is >= 6 and <= StripeSize && targetMbps >= VideoAdaptation.MinimumBitrateMbps;
        int divisor = constrained ? 16 : 9;
        if (prioritize && (small || medium))
            divisor = pending >= 8 && targetMbps > 2 ? 5 : 6;
        parityCredit = Math.Min(2 * Packet, parityCredit + budget / divisor);
        if (!independent && arrival != 0 && parts <= StripeSize)
        {
            // A missing small reference can block the queue before loss feedback.
            // Spend only saturated credit here, leaving one packet for a backlog.
            bool spare = hevc && small && parityCredit == 2 * Packet &&
                ((fps >= 50 && targetMbps is >= 1 and <= 2 && pending >= 2) ||
                 (!VerifiedLocal && fps == 120 && targetMbps is > 2 and <= VideoAdaptation.MobileScrollMbps && pending is >= 1 and <= 4));
            if (!medium && !spare && !(prioritize && small) && !Protect(id, parts, pending)) return 0;
            // Borrow at most one packet when the queue suddenly fills.
            // Pay it back before spending on less urgent pictures.
            bool borrow = (prioritize && small && pending >= 8) || (medium && parts >= 7 && pending >= 4);
            int cost = borrow ? 0 : prioritize && !small && !medium ? 2 * Packet : Packet;
            if (parityCredit < cost) return 0;
            parityCredit -= Packet;
            return 1;
        }
        int stripes = (parts + StripeSize - 1) / StripeSize;
        parityCredit = Math.Max(0, parityCredit - stripes * Packet);
        return stripes;
    }

    internal bool Protect(uint id, int parts, uint pending = 0) => ForwardErrorCorrection && parts > 1 &&
        (arrival == 0 || parts > StripeSize || (id <= 60 && parts >= 9) ||
            (pending >= 6 && parts <= 6) || id <= protectThrough || (id <= gapThrough && parts >= 4));

    internal void Arrived(uint id, bool loss, bool shared = false)
    {
        if (id == 0 || id < arrival || id > last || failed) return;
        if (id == arrival)
        {
            RepeatedArrival?.Invoke(id);
            return;
        }
        if (shared) Interlocked.Exchange(ref sharedPause, 1);
        if (loss) protectThrough = (uint)Math.Min(uint.MaxValue, (long)last + 120);
        arrival = id;
    }

    // Reserve history for paced probes and one independent recovery picture.
    public bool HasBurstRoom(uint through, int fps, double targetMbps, bool timelyFeedback = false,
        bool allowRefresh = false)
    {
        bool motion = allowRefresh && fps >= 50;
        int limit = motion ? Math.Min(Window - 4, (fps * 3 + 9) / 10) : Math.Min(Window - 2, (fps + 3) / 4);
        if (failed || targetMbps == 0 || last <= through || last - through >= limit) return false;
        // A sudden feedback pause on a healthy 60 fps route can otherwise
        // add a second pause while we wait for the first spaced probe.
        int budgetMs = motion ? (timelyFeedback ? 250 : 200) : timelyFeedback && fps >= 50 ? 200 : 150;
        return FitsWireBudget(through, (int)(targetMbps * 125 * budgetMs));
    }

    private bool FitsWireBudget(uint through, int remaining)
    {
        for (uint id = last; id > through; id--)
        {
            var frame = history[id % Window];
            if (frame?.Number != id || frame.WireBytes == 0) return false;
            remaining -= frame.WireBytes;
            if (remaining <= 0) return false;
        }
        return true;
    }

    internal bool NeedsRefresh(uint id, double sinceRefreshMs = double.PositiveInfinity)
    {
        var frame = Volatile.Read(ref history[id % Window]);
        // A newer independent picture can already restart this chain.
        if (id <= arrival || lastIndependent > id || frame?.Number != id || frame.Buffered) return false;
        int held = BufferedAfter(id);
        return held >= 2 && sinceRefreshMs >= (held >= 4 ? 500 : 2000);
    }

    // Count only complete pictures held ahead of the missing reference.
    // Keep their original ciphertext and their place in the replay window.
    public int BufferedAfter(uint through) => BufferedAfter(through, out _);

    public int BufferedAfter(uint through, out int wireBytes)
    {
        uint end = last;
        int count = 0;
        wireBytes = 0;
        for (uint i = 0; i < Window && i < end && end - i > through; i++)
        {
            var frame = Volatile.Read(ref history[(end - i) % Window]);
            if (frame?.Number != end - i || !frame.Buffered) continue;
            count++;
            wireBytes += frame.WireBytes;
        }
        return count;
    }

    // A paced replay can span multiple frame intervals. Keep ACKs and control
    // hints on the socket reader. Only the repair task spends fragment retries.
    private readonly Channel<(uint Id, uint Index, long Queued)> repairs =
        Channel.CreateBounded<(uint, uint, long)>(new BoundedChannelOptions(Window)
        {
            SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest
        });

    internal ValueTask HandleRequestAsync(uint id, uint index, CancellationToken stop)
    {
        if (index is ReturnRequest or BufferedPicture or RefreshRequest or uint.MaxValue - 1)
            return RepairAsync(id, index, stop);
        if (id > arrival && id <= last && (index == HandoffRepair ? suspendedAfter != 0 : !failed))
            repairs.Writer.TryWrite((id, index, Stopwatch.GetTimestamp()));
        return ValueTask.CompletedTask;
    }

    // A repeated arrival can reach us after the original recovery picture
    // was lost. Reuse its sealed fragments and the ordinary repair limits.
    internal void ReplayStallKey(uint id)
    {
        var frame = Volatile.Read(ref history[id % Window]);
        if (id == lastIndependent && id > arrival && !failed && frame?.Number == id &&
            !frame.Buffered && frame.Repairs.Length <= 32)
            repairs.Writer.TryWrite((id, uint.MaxValue, Stopwatch.GetTimestamp()));
    }

    internal async Task RunRepairsAsync(CancellationToken stop)
    {
        await foreach (var item in repairs.Reader.ReadAllAsync(stop))
        {
            stop.ThrowIfCancellationRequested();
            // Drop old work after a burst. RepairAsync also checks that the
            // original picture is still outstanding on the requested route.
            if (Stopwatch.GetElapsedTime(item.Queued).TotalMilliseconds > 80) continue;
            try { await RepairAsync(item.Id, item.Index, stop); }
            catch (SocketException) { } // A failed copy must not stop incoming receipts.
        }
    }

    public async ValueTask RepairAsync(uint id, uint index, CancellationToken stop)
    {
        if (index == HandoffRepair)
        {
            // The phone has verified a reply on the recovering path. Race
            // just the original encrypted head against TLS, once per detour.
            // This spends no new sequence number or acknowledgment credit.
            uint boundary = suspendedAfter;
            var head = Volatile.Read(ref handoffHead);
            if (boundary == 0 || head is null || head.Number != id || id <= arrival ||
                Stopwatch.GetElapsedTime(suspendedAt).TotalSeconds >= 1 ||
                Interlocked.CompareExchange(ref handoffHead, null, head) != head) return;
            for (int i = 0; i < head.Repairs.Length; i++)
            {
                if (i == 4) await Task.Delay(1, stop);
                if (suspendedAfter != boundary || id <= arrival) break;
                if (head.Repairs[i] >= 2) continue;
                head.Repairs[i]++;
                await SendRepairAsync(head.Fragment(i), stop);
            }
            return;
        }
        if (index == ReturnRequest)
        {
            if (id != 0 && id == SuspendedAfter) ReturnHint?.Invoke(id);
            return;
        }
        var frame = Volatile.Read(ref history[id % Window]);
        if (failed || frame is null || frame.Number != id || id <= arrival) return;
        // Both hints use the authenticated repair packet. Neither is a
        // cumulative arrival, a decoder receipt, or a change of route.
        if (index is BufferedPicture or RefreshRequest)
        {
            if (RecoveryHint is { } notify && !frame.Buffered)
            {
                if (index == BufferedPicture)
                {
                    frame.Buffered = true;
                    gapThrough = (uint)Math.Min(uint.MaxValue, (long)last + 8);
                }
                notify(id, index == RefreshRequest);
            }
            return;
        }
        if (frame.Buffered) return;
        // -2 is the optional signed shortcut for a reliable TLS request.
        // The relay copy writer owns the tagged response on TLS.
        if (index == uint.MaxValue - 1)
        {
            RelayHint?.Invoke(id);
            return;
        }
        // An authenticated all-ones index means a later picture arrived first.
        // Send one paced copy, reusing the original ciphertext. Limit a single
        // request to 32 datagrams even for a large refresh picture.
        if (index == uint.MaxValue)
        {
            int count = Math.Min(32, frame.Repairs.Length);
            for (int i = 0; i < count; i++)
            {
                if (frame.Repairs[i] != 0) continue;
                if (i != 0 && i % 4 == 0) await Task.Delay(1, stop);
                if (failed || id <= arrival || frame.Buffered || Volatile.Read(ref history[id % Window]) != frame) break;
                frame.Repairs[i]++;
                await SendRepairAsync(frame.Fragment(i), stop);
            }
            return;
        }
        if (index >= frame.Repairs.Length || frame.Repairs[index] >= 2) return;
        frame.Repairs[index]++;
        await SendRepairAsync(frame.Fragment((int)index), stop);
    }

    private async ValueTask SendRepairAsync(ReadOnlyMemory<byte> fragment, CancellationToken stop)
    {
        await socket.SendAsync(fragment, stop);
        Interlocked.Add(ref wireBytes, fragment.Length);
    }

    // Race a contiguous prefix of the outstanding UDP window on TLS. The
    // original one-picture byte budget also bounds a multi-picture reply.
    public async ValueTask CopyToRelayAsync(Stream tls, uint id, bool window, CancellationToken stop)
    {
        // The UDP sender can wrap history during the write. Snapshot only
        // complete records and never promise a tag for a future picture.
        uint end = last, included = id - 1;
        int budget = 65536, used = 0;
        var batch = new byte[budget + RepairWindow * 8];
        bool extend = window && BufferedAfter(id) > 0;
        for (uint number = id; ; number++)
        {
            var frame = Volatile.Read(ref history[number % Window]);
            var data = !failed && id > arrival && number <= end && frame?.Number == number &&
                !frame.Buffered && frame.Plain.Length <= budget ? frame.Plain : Array.Empty<byte>();
            budget -= data.Length;
            bool more = window && data.Length != 0 && number < end && number - id < RepairWindow - 1 &&
                budget >= 13 && (number == id || extend);
            BinaryPrimitives.WriteUInt32BigEndian(batch.AsSpan(used), number);
            BinaryPrimitives.WriteInt32BigEndian(batch.AsSpan(used + 4), more ? -data.Length : data.Length);
            data.CopyTo(batch, used + 8);
            used += 8 + data.Length;
            if (data.Length != 0) included = number;
            if (!more) break;
        }
        await tls.WriteAsync(batch.AsMemory(0, used), stop);
        Interlocked.Add(ref wireBytes, used);
        firstCopy = id;
        lastCopy = included;
    }

    // A zero length and marker -2 tell the viewer to use its authenticated
    // UDP copy of the next record. Only a viewer supplying a mask sees this.
    private static readonly byte[] CachedPicture = [0, 0, 0, 0, 255, 255, 255, 254];

    // Count only full records still owed after the tagged prefix and cache.
    public bool HasReplayBacklog(uint next, uint cache, double hevcMbps = 0)
    {
        int owed = 0, bytes = 0;
        for (uint id = next; id <= last && id - next < Window; id++)
        {
            if (id >= firstCopy && id <= lastCopy) continue;
            if ((cache & (1u << (int)(id - next))) != 0) continue;
            if (++owed >= RepairWindow) return true;
            // A single large reference plus its successors can cost more
            // than a fresh IDR even when fewer than six pictures are owed.
            if (hevcMbps >= 1 && history[id % Window] is { } frame && frame.Number == id)
            {
                bytes += frame.Plain.Length;
                // At higher rates even one post-stall picture can exceed
                // 120 ms of video. Keep the thin-route single-picture replay.
                if ((owed >= 2 || hevcMbps > 2) && bytes >= Math.Max(24_000, hevcMbps * 125 * 120)) return true;
            }
        }
        return false;
    }

    // The encoder can decline a forced keyframe. Only replace a replay when
    // the first VCL NAL is an IDR following the parameter sets it needs.
    internal static bool Independent(VideoFrame frame)
    {
        if (frame.Codec is not (FrameCodec.H264 or FrameCodec.Hevc420)) return false;
        bool hevc = frame.Codec == FrameCodec.Hevc420;
        bool vps = !hevc, sps = false, pps = false;
        var data = frame.Data.Span;
        int start;
        while ((start = data.IndexOf("\0\0\u0001"u8)) >= 0)
        {
            data = data[(start + 3)..];
            if (data.Length < (hevc ? 3 : 2)) break;
            int type = hevc ? (data[0] >> 1) & 63 : data[0] & 31;
            if (hevc ? type <= 31 : type is >= 1 and <= 5)
                return vps && sps && pps && (hevc ? type is 19 or 20 : type == 5);
            if (hevc && type == 32) vps = true;
            if (type == (hevc ? 33 : 7)) sps = true;
            if (type == (hevc ? 34 : 8)) pps = true;
        }
        return false;
    }

    public async Task ResumeAsync(SslStream tls, uint next, uint cache, CancellationToken stop, bool restart = false)
    {
        failed = true;
        // Keep at most six datagrams alive after clearing the replay window.
        var head = history[next % Window];
        handoffHead = head?.Number == next && next < last && (cache & 1) == 0 &&
            !head.Buffered && head.Repairs.Length <= 6 ? head : null;
        suspendedAt = Stopwatch.GetTimestamp();
        suspendedAfter = last;
        uint firstMissing = next;
        if (restart)
        {
            // The very next TLS record is the verified IDR. Advance only the
            // replay cursor. The sender still needs a real receipt for it.
            var marker = new byte[12];
            BinaryPrimitives.WriteInt32BigEndian(marker.AsSpan(4), -3);
            BinaryPrimitives.WriteUInt32BigEndian(marker.AsSpan(8), checked(last + 1));
            await tls.WriteAsync(marker, stop);
            Array.Clear(history);
            return;
        }
        // The viewer drains tagged records before ordinary replay, even
        // if UDP already supplied some of the same pictures.
        if (next >= firstCopy && next <= lastCopy) next = lastCopy + 1;
        for (uint id = next; id <= last; id++)
        {
            var frame = history[id % Window];
            if (frame is null || frame.Number != id) throw new InvalidDataException("Missing relay recovery picture.");
            // A tagged backup above can advance next. Keep the bitmap based
            // on the original gap, including when there are multiple holes.
            bool cached = (cache & (1u << (int)(id - firstMissing))) != 0;
            await tls.WriteAsync(cached ? CachedPicture : frame.Plain, stop);
        }
        Array.Clear(history);
    }

    // Relay pictures consume the same sequence numbers. Never rewind the GCM nonce.
    public void ResumeDirect(uint sent)
    {
        if ((!failed && last != 0) || sent < last) throw new InvalidOperationException("Invalid direct video boundary.");
        suspendedAfter = 0;
        Volatile.Write(ref handoffHead, null);
        last = sent;
        TakeWireBytes();
        TakeSharedPause();
        spareBytes = 0;
        gapThrough = 0;
        failed = false;
    }

    public void Dispose() => cipher.Dispose();
}
