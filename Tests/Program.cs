using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Threading.Channels;
using Arcsec;

{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    using var sender = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    using var peer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    sender.Connect((IPEndPoint)peer.Client.LocalEndPoint!);
    using var media = new DirectVideo(sender, RandomNumberGenerator.GetBytes(32));
    using var held = new HeldCopy();
    using var tls = new SslStream(new MemoryStream());
    var receipts = new Session.VideoReceipts(true, media) { RelayWindowEnabled = true };
    var pump = receipts.RunCopiesAsync(held, timeout.Token);
    receipts.RequestRepair(0);
    async Task SendPicture(byte id)
    {
        Check(!await receipts.WaitForRoomAsync(tls, 60, 3, null, timeout.Token), "direct route stays open");
        receipts.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
        await media.SendAsync(new byte[12], new byte[] { id }, 60, timeout.Token);
        receipts.RecordSize(media.LastPictureBytes);
        await peer.ReceiveAsync(timeout.Token);
    }
    await SendPicture(1);
    await SendPicture(2);
    receipts.RequestRepair(1);
    await held.Started.Task.WaitAsync(timeout.Token);
    var clock = Stopwatch.StartNew();
    for (byte id = 3; id <= 62; id++)
    {
        int due = (id - 2) * 1000 / 60 - (int)clock.ElapsedMilliseconds;
        if (due > 0) await Task.Delay(due, timeout.Token);
        await SendPicture(id);
        if (id == 7 || id == 13) receipts.RequestRepair(id);
        media.Arrived(id, false);
        receipts.Received(id, direct: true);
    }
    receipts.RequestRelay(63, 0);
    var route = receipts.WaitForRoomAsync(tls, 60, 3, null, timeout.Token);
    Check(!route.IsCompleted, "relay handoff waits for the tagged prefix");
    held.Release.TrySetResult();
    Check(await route, "handoff proceeds after the last copy");
    byte[] reply = held.ToArray();
    Check(reply.Length == 50 && BinaryPrimitives.ReadInt32BigEndian(reply.AsSpan(4)) == -13 &&
        reply[20] == 1 && BinaryPrimitives.ReadInt32BigEndian(reply.AsSpan(25)) == 13 && reply[41] == 2 &&
        BinaryPrimitives.ReadInt64BigEndian(reply.AsSpan(42)) == 13L << 32,
        "history wrap preserves the original batch and just the newest queued response");
    timeout.Cancel();
    await ObserveStopAsync(pump);
    Console.WriteLine("PASS 60 UDP pictures during a one-second relay write stall and ordered handoff");
}

{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    using var sender = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    using var peer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    sender.Connect((IPEndPoint)peer.Client.LocalEndPoint!);
    using var media = new DirectVideo(sender, RandomNumberGenerator.GetBytes(32));
    using var tls = new SslStream(new MemoryStream());
    int keys = 0;
    var receipts = new Session.VideoReceipts(true, media) {
        RelayWindowEnabled = true, RelayRefreshEnabled = true, RequestKeyFrame = () => keys++
    };
    receipts.RequestRepair(0);
    for (uint id = 1; id <= 70; id++)
    {
        receipts.Sending(Stopwatch.GetTimestamp() - Stopwatch.Frequency * (id <= 60 ? 60 : 800) / 1000, FrameCodec.Hevc420);
        await media.SendAsync(new byte[12], new byte[1], 60, timeout.Token);
        receipts.RecordSize(6000);
        await peer.ReceiveAsync(timeout.Token);
        if (id <= 60) { media.Arrived(id, false); receipts.Received(id, direct: true); }
    }
    var outage = Stopwatch.StartNew();
    Check(!await receipts.WaitForRoomAsync(tls, 60, 4.5, null, timeout.Token) && keys == 1, "one stall IDR");
    receipts.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420, stallKey: true);
    await media.SendAsync(new byte[12], new byte[1], 60, timeout.Token, independent: true, hevc: true, stallKey: true);
    var lost = (await peer.ReceiveAsync(timeout.Token)).Buffer;
    receipts.RecordSize(media.LastPictureBytes);
    var pump = media.RunRepairsAsync(timeout.Token);
    media.Arrived(60, false);
    await Task.Delay(Math.Max(90, 400 - (int)outage.ElapsedMilliseconds), timeout.Token);
    Check(peer.Available == 0, "no duplicate while the original IDR is in flight");
    media.Arrived(60, false);
    var rescued = (await peer.ReceiveAsync(timeout.Token)).Buffer;
    Check(lost.SequenceEqual(rescued) && keys == 1 &&
        receipts.Snapshot(FrameCodec.Hevc420, TimeSpan.Zero).ReceiptNumber == 60,
        "after 400 ms of loss the last repeat recovers the original IDR without false credit");
    timeout.Cancel();
    await ObserveStopAsync(pump);
    Console.WriteLine("PASS 400 ms outage reuses the lost HEVC recovery picture");
}

{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    using var sender = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    using var peer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    sender.Connect((IPEndPoint)peer.Client.LocalEndPoint!);
    using var media = new DirectVideo(sender, RandomNumberGenerator.GetBytes(32));
    media.RecoveryHint = (_, _) => { };
    byte[] last = [];
    for (int i = 0; i < 3; i++)
    {
        await media.SendAsync(new byte[12], new byte[1], 60, timeout.Token);
        last = (await peer.ReceiveAsync(timeout.Token)).Buffer;
    }
    // Hold back the consumer so both the cumulative and selective receipts
    // deterministically overtake the repairs, without depending on timer speed.
    await media.HandleRequestAsync(1, uint.MaxValue, timeout.Token);
    await media.HandleRequestAsync(2, 0, timeout.Token);
    media.Arrived(1, false);
    await media.HandleRequestAsync(2, DirectVideo.BufferedPicture, timeout.Token);
    Check(media.BufferedAfter(1) == 1, "selective receipt must run on the reader");
    await media.HandleRequestAsync(3, 0, timeout.Token);
    var repairs = media.RunRepairsAsync(timeout.Token);
    Check((await peer.ReceiveAsync(timeout.Token)).Buffer.SequenceEqual(last),
        "only the still missing picture is repaired");
    timeout.Cancel();
    await ObserveStopAsync(repairs);
    Console.WriteLine("PASS UDP receipts overtake queued repairs and cancel stale copies");
}

{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(7));
    using var sender = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    using var peer = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    sender.Connect((IPEndPoint)peer.Client.LocalEndPoint!);
    var key = RandomNumberGenerator.GetBytes(32);
    using var media = new DirectVideo(sender, key);
    using var cipher = new AesGcm(key, 16);
    byte[] expected = RandomNumberGenerator.GetBytes(2000);
    await media.SendAsync(expected.AsMemory(0, 12), expected.AsMemory(12), 60, timeout.Token);
    byte[] first = (await peer.ReceiveAsync(timeout.Token)).Buffer;
    byte[] second = (await peer.ReceiveAsync(timeout.Token)).Buffer;
    var hints = new List<uint>();
    media.RelayHint = hints.Add;
    await media.RepairAsync(1, uint.MaxValue - 1, timeout.Token);
    await media.RepairAsync(1, 0, timeout.Token);
    byte[] repair = (await peer.ReceiveAsync(timeout.Token)).Buffer;
    Check(first.SequenceEqual(repair), "UDP repair must reuse the sealed packet");
    await media.RepairAsync(1, uint.MaxValue, timeout.Token);
    var tail = (await peer.ReceiveAsync(timeout.Token)).Buffer;
    Check(second.SequenceEqual(tail), "whole-picture recovery skips fragments already retried and preserves the short tail");
    Check(media.TakeWireBytes() == 2 * (first.Length + second.Length) && media.TakeWireBytes() == 0,
        "charge each original and recovered datagram once");
    byte[] decoded = new byte[expected.Length];
    foreach (var part in new[] { second, repair })
    {
        int offset = BinaryPrimitives.ReadInt32BigEndian(part.AsSpan(8)) * 1172;
        cipher.Decrypt(part.AsSpan(0, 12), part.AsSpan(12, part.Length - 28), part.AsSpan(part.Length - 16),
            decoded.AsSpan(offset, part.Length - 28), part.AsSpan(0, 12));
    }
    Check(expected.SequenceEqual(decoded), "Repaired UDP picture must include original header and data in order");
    Console.WriteLine("PASS encrypted UDP picture reassembly and missing fragment recovery");

    // Two adjacent losses are in separate stripes. The last part is short.
    media.ForwardErrorCorrection = true;
    expected = RandomNumberGenerator.GetBytes(12 * 1172 + 19);
    await media.SendAsync(expected.AsMemory(0, 12), expected.AsMemory(12), 60, timeout.Token);
    decoded = new byte[expected.Length];
    for (int i = 0; i < 15; i++)
    {
        var packet = (await peer.ReceiveAsync(timeout.Token)).Buffer;
        int index = BinaryPrimitives.ReadInt32BigEndian(packet.AsSpan(8));
        if (index is 11 or 12) continue;
        byte[] plain = new byte[packet.Length - 28];
        cipher.Decrypt(packet.AsSpan(0, 12), packet.AsSpan(12, plain.Length), packet.AsSpan(packet.Length - 16),
            plain, packet.AsSpan(0, 12));
        if (index >= 0) plain.CopyTo(decoded, index * 1172);
        else
        {
            int missing = ~index == 0 ? 12 : 11;
            for (int offset = (~index) * 1172; offset < expected.Length; offset += 2 * 1172)
                for (int j = 0; j < plain.Length && offset + j < expected.Length; j++)
                    plain[j] ^= decoded[offset + j];
            Array.Copy(plain, 0, decoded, missing * 1172, Math.Min(1172, expected.Length - missing * 1172));
        }
    }
    Check(decoded.SequenceEqual(expected), "UDP parity must recover adjacent losses including a short tail");
    Check(media.TakeWireBytes() == expected.Length + 13 * 28 + 2 * 1200, "wire cost includes both parity stripes");
    Check(!media.HasBurstRoom(0, 60, 1) && media.HasBurstRoom(1, 60, 1) &&
          !media.HasBurstRoom(1, 60, 0) && !media.HasBurstRoom(0, 8, 5),
        "Extra send slots require room for the unacknowledged datagrams including parity and a bounded time window");
    Check(media.HasBurstRoom(0, 60, 1, timelyFeedback: true) &&
          !media.HasBurstRoom(0, 30, 1, timelyFeedback: true) && !media.HasBurstRoom(0, 60, 0, timelyFeedback: true),
        "Only a healthy high-rate stream gets the extra 50 ms of byte budget");
    Check(media.HasBurstRoom(0, 60, 1, allowRefresh: true) &&
          !media.HasBurstRoom(0, 30, 1, allowRefresh: true),
        "Only refresh-capable motion extends a delayed route's budget");
    media.RecoveryHint = (id, refresh) => { if (!refresh) hints.Add(id); };
    await media.RepairAsync(2, DirectVideo.BufferedPicture, timeout.Token);
    await media.RepairAsync(2, DirectVideo.BufferedPicture, timeout.Token);
    Check(media.BufferedAfter(0) == 1 && media.BufferedAfter(2) == 0 && hints.Count == 2,
        "Duplicate selective receipts grant only one slot and expire with ordered arrival");
    await media.RepairAsync(1, uint.MaxValue - 1, timeout.Token);
    Check(hints[^1] == 1, "A later buffered picture must not acknowledge an earlier reference");
    hints.Clear();
    media.Arrived(1, false);
    await media.RepairAsync(1, uint.MaxValue - 1, timeout.Token);
    Check(hints.Count == 0, "Relay hints apply only to outstanding pictures and leave UDP repairs intact");
    Check(!media.Protect(11, 8) && media.Protect(11, 9) && !media.Protect(61, 12) && media.Protect(61, 13),
        "After startup, steady delivery keeps parity on multi-stripe pictures");
    Check(media.Protect(3, 6) && !media.Protect(3, 3) && !media.Protect(11, 6),
        "A selective receipt briefly protects motion without padding tiny updates");
    Check(!media.Protect(61, 4, 5) && media.Protect(61, 2, 6) && media.Protect(61, 6, 6) &&
        !media.Protect(61, 7, 6) && !media.Protect(61, 1, 6), "A backlog protects only small fragmented pictures");
    media.Arrived(2, true);
    Check(media.Protect(3, 5) && !media.Protect(123, 5), "loss enables a bounded parity interval");
    int extraParity = 0;
    for (uint id = 3; id < 51; id++) extraParity += media.ParityStripes(id, 4, 4000, 60, 2, 8, false);
    Check(extraParity is >= 25 and <= 28 && media.ParityStripes(51, 4, 4000, 60, 2, 8, true) == 1,
        "constrained parity is budgeted across small pictures while independent pictures stay protected");
    int protection = 0;
    for (uint id = 123; id < 147; id++) protection += media.ParityStripes(id, 5, 5193, 60, 2.5, 10, false);
    Check(protection is >= 19 and <= 22, "prioritize five-part references above the emergency rate within budget");
    int mediumParity = 0;
    for (uint id = 150; id < 182; id++)
        mediumParity += media.ParityStripes(id, 8, 8475, 60, 3, 4, false, hevc: true);
    Check(mediumParity > 0 && mediumParity * 1200 <= 32 * 6250 / 16 + 3 * 1200 &&
          media.ParityStripes(182, 8, 8475, 60, 3, 4, false) == 0,
        "HEVC gets bounded medium-picture parity without padding steady AVC");
    for (uint id = 183; id < 207; id++)
        media.ParityStripes(id, 3, 2800, 60, 1.25, 1, false, hevc: true);
    Check(media.ParityStripes(207, 3, 2800, 60, 1.25, 2, false, hevc: true) == 1 &&
          media.ParityStripes(208, 3, 2800, 60, 1.25, 3, false, hevc: true) == 0 &&
          media.ParityStripes(209, 3, 2800, 60, 1.25, 4, false, hevc: true) == 1,
        "spare low-rate HEVC parity protects a small reference and keeps a packet for rising backlog");
    int mobileParity = 0;
    for (uint id = 210; id < 242; id++)
        mobileParity += media.ParityStripes(id, 3, 3000, 120, 3, 2, false, hevc: true);
    Check(mobileParity > 0 && mobileParity * 1200 <= 32 * 3000 / 16 + 1200,
        "spare parity covers three-packet cellular references within the existing byte budget");
    media.ForwardErrorCorrection = false;
    Check(!media.Protect(3, 40) && !media.Protect(61, 4, 6), "parity remains opt-in");
    Console.WriteLine("PASS authenticated UDP parity with adjacent losses");

    // #3 is already on the backup connection. #4 and #6 are cached, but
    // #5 still needs its full payload. The mask stays relative to #3.
    using var relay = new TcpListener(IPAddress.Loopback, 0);
    relay.Start();
    using var phone = new TcpClient();
    await phone.ConnectAsync((IPEndPoint)relay.LocalEndpoint, timeout.Token);
    using var pc = await relay.AcceptTcpClientAsync(timeout.Token);
    using var identity = Invitation.CreateDeviceIdentity();
    using var tx = new SslStream(pc.GetStream());
    using var rx = new SslStream(phone.GetStream(), false, (_, cert, _, _) =>
        cert is not null && cert.GetRawCertData().SequenceEqual(identity.RawData));
    await Task.WhenAll(tx.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = identity }, timeout.Token),
        rx.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" }, timeout.Token));
    byte[] record = new byte[13];
    for (byte id = 3; id <= 6; id++)
    {
        record[12] = id;
        await media.SendAsync(record.AsMemory(0,12), record.AsMemory(12), 60, timeout.Token);
    }
    await media.RepairAsync(4, DirectVideo.BufferedPicture, timeout.Token);
    Check(!media.NeedsRefresh(3), "a single reordered picture is weak evidence of loss");
    await media.RepairAsync(6, DirectVideo.BufferedPicture, timeout.Token);
    Check(media.NeedsRefresh(3) && !media.NeedsRefresh(4), "two later complete pictures confirm the hole at #3");
    media.TakeWireBytes();
    await media.CopyToRelayAsync(tx, 3, false, timeout.Token);
    Check(media.TakeWireBytes() == 21, "include the tagged relay backup in the direct budget");
    Check(!media.HasReplayBacklog(1, 0), "A tagged backup does not count toward the replay backlog");
    await media.ResumeAsync(tx, 3, 0b1010, timeout.Token);
    var replay = new byte[8 + 13 + 8 + 13 + 8];
    await rx.ReadExactlyAsync(replay, timeout.Token);
    Check(replay[20] == 3 && BinaryPrimitives.ReadInt64BigEndian(replay.AsSpan(21)) == 0xffff_fffeL &&
          replay[41] == 5 && BinaryPrimitives.ReadInt64BigEndian(replay.AsSpan(42)) == 0xffff_fffeL,
        "Cached records must stay in order across a tagged prefix and an intervening hole");
    await media.SendAsync(record.AsMemory(0,12), record.AsMemory(12), 60, timeout.Token, independent: true);
    Check(!media.NeedsRefresh(3), "avoid a second recovery frame while an independent picture is in flight");
    media.Arrived(3, false);
    Check(!media.NeedsRefresh(3), "cancel refresh when the missing picture arrives");
    Console.WriteLine("PASS sparse relay replay after a tagged backup");

    int slowWaits = 0;
    await media.SendAsync(record.AsMemory(0,12), new byte[10_500], 60, timeout.Token,
        waitForFrame: async (_, token) => { slowWaits++; await Task.Delay(12, token); }, targetMbps: 5);
    Check(slowWaits <= 1, "a late wake must not keep stalling a small UDP picture");

    // Reproduce eight outstanding pictures behind a missing HEVC reference.
    // The oldest is past the age limit and the wire bytes also fill the budget.
    var source = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    source.Connect((IPEndPoint)peer.Client.LocalEndPoint!);
    using var blocked = new DirectVideo(source, RandomNumberGenerator.GetBytes(32));
    int selectiveRefreshes = 0;
    var window = new Session.VideoReceipts(true, blocked) {
        RelayWindowEnabled = true, RelayRefreshEnabled = true, RequestKeyFrame = () => selectiveRefreshes++
    };
    window.RequestRepair(0);
    for (int i = 0; i < 8; ++i)
    {
        window.Sending(Stopwatch.GetTimestamp() - Stopwatch.Frequency / 3, FrameCodec.Hevc420);
        await blocked.SendAsync(new byte[24], new byte[8227], 60, timeout.Token);
        window.RecordSize(blocked.LastPictureBytes);
    }
    Check(!blocked.HasReplayBacklog(5, 0) && blocked.HasReplayBacklog(5, 0, 1.5) &&
        !blocked.HasReplayBacklog(5, 0b1100, 1.5), "price only uncached HEVC records in a short relay replay");
    var slot = window.WaitForRoomAsync(tx, 60, 3, null, timeout.Token).AsTask();
    Check(!slot.IsCompleted, "a silent full window stays bounded");
    await blocked.RepairAsync(2, DirectVideo.BufferedPicture, timeout.Token);
    await blocked.RepairAsync(2, DirectVideo.BufferedPicture, timeout.Token);
    Check(!slot.IsCompleted, "a single or repeated selective receipt cannot release a stalled window");
    window.RefreshIfBlocked(true);
    Check(selectiveRefreshes == 0, "a single buffered picture cannot trigger a post-stall IDR");
    await blocked.RepairAsync(3, DirectVideo.BufferedPicture, timeout.Token);
    Check(!await slot && window.Snapshot(FrameCodec.Hevc420, TimeSpan.Zero).ReceiptNumber == 0 &&
        !blocked.NeedsRefresh(1, 1000), "two complete successors grant pacing credit only");
    window.RefreshIfBlocked(true);
    Check(selectiveRefreshes == 1, "a stalled HEVC stream can refresh on new selective progress");
    await blocked.RepairAsync(4, DirectVideo.BufferedPicture, timeout.Token);
    await blocked.RepairAsync(5, DirectVideo.BufferedPicture, timeout.Token);
    Check(!blocked.NeedsRefresh(1, 499) && blocked.NeedsRefresh(1, 600),
        "a severe stall can shorten the refresh cooldown without removing it");
    Console.WriteLine("PASS bounded HEVC parity, selective send credit and accelerated recovery");

    // The feedback stall at picture 3836 left only 6194 bytes unacknowledged.
    window.Received(8, true);
    window.Sending(Stopwatch.GetTimestamp() - Stopwatch.Frequency / 25, FrameCodec.H264);
    window.RecordSize(3000);
    window.Received(9, true);
    window.Sending(Stopwatch.GetTimestamp() - Stopwatch.Frequency / 25, FrameCodec.H264);
    window.RecordSize(3000);
    window.Received(10, true);
    window.Sending(Stopwatch.GetTimestamp() - Stopwatch.Frequency * 292 / 1000, FrameCodec.H264);
    window.RecordSize(6194);
    var elapsed = Stopwatch.StartNew();
    for (int i = 0; i < 2; i++)
    {
        Check(!await window.WaitForRoomAsync(tx, 60, 3, null, timeout.Token), "probe a nearly drained stale queue");
        window.Sending(Stopwatch.GetTimestamp(), FrameCodec.H264);
        window.RecordSize(6000);
    }
    slot = window.WaitForRoomAsync(tx, 60, 3, null, timeout.Token).AsTask();
    Check(elapsed.ElapsedMilliseconds >= 100 && !slot.IsCompleted &&
        window.Snapshot(FrameCodec.H264, TimeSpan.Zero).ReceiptNumber == 10, "pace and bound probes without advancing ACKs");
    Check(window.AckWaitTime == TimeSpan.Zero, "selective progress and probe timeouts are not advancing ACKs");
    await Task.Delay(25, timeout.Token);
    window.Received(13, true);
    Check(!await slot && window.RoomTime.TotalMilliseconds >= 80 && window.AckWaitTime.TotalMilliseconds >= 15 &&
        window.AckWaitTime + window.WakeTime <= window.RoomTime, "measure time blocked until cumulative feedback");
    Console.WriteLine($"ACK stall: room {window.RoomTime.TotalMilliseconds:F1} ms, ACK {window.AckWaitTime.TotalMilliseconds:F1} ms, wake {window.WakeTime.TotalMilliseconds:F1} ms");
    Console.WriteLine("PASS two spaced probes after delayed cumulative feedback");

    // Reuse the retained hole at #1 with four complete pictures behind it.
    int quickRefreshes = 0;
    var quick = new Session.VideoReceipts(true, blocked) {
        RelayWindowEnabled = true, TrialShortRefresh = true, RequestKeyFrame = () => quickRefreshes++
    };
    quick.RequestRepair(0);
    for (int i = 0; i < 8; ++i) quick.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
    for (int i = 0; i < 4; ++i)
    {
        if (i != 0) await Task.Delay(90, timeout.Token);
        await blocked.RepairAsync(1, DirectVideo.RefreshRequest, timeout.Token);
        quick.RefreshIfBlocked();
        await blocked.RepairAsync(1, DirectVideo.RefreshRequest, timeout.Token);
        quick.RefreshIfBlocked();
        Check(quickRefreshes == Math.Min(3, i + 1), "bound short HEVC refreshes to three per two seconds without duplicates");
    }
    Console.WriteLine("PASS short HEVC refresh spacing and rolling cap");

    using var direct = new DirectVideo(new UdpClient(), RandomNumberGenerator.GetBytes(32));
    using (var pulses = new MemoryStream())
    using (var end = new CancellationTokenSource())
    {
        var paired = new Session.VideoReceipts(true, direct);
        var sampling = paired.ProbeRelayAsync(pulses, end.Token);
        var copies = paired.RunCopiesAsync(tx, end.Token);
        await paired.RelayWriter.WaitAsync(timeout.Token);
        paired.EnablePathTiming();
        Check(direct.PathTiming, "enable path feedback on the initial UDP route");
        await Task.Delay(80, timeout.Token);
        Check(pulses.Length == 0 && paired.WaitForRoomAsync(tx, 60, 3, null, timeout.Token).IsCompletedSuccessfully,
            "skip probes when TLS is busy without pausing direct video");
        paired.RequestRepair(0);
        paired.RequestRepair(1);
        var copy = paired.WaitForRoomAsync(tx, 60, 3, null, timeout.Token);
        await Task.Delay(30, timeout.Token);
        Check(copy.IsCompletedSuccessfully && !await copy, "TLS contention leaves UDP free");
        paired.RelayWriter.Release();
        var empty = new byte[8];
        await rx.ReadExactlyAsync(empty, timeout.Token);
        await paired.RelayWriter.WaitAsync(timeout.Token);
        var timing = paired.TakeCopyTiming();
        paired.RelayWriter.Release();
        Check(timing.Writer.TotalMilliseconds >= 20 && timing.Queue >= timing.Writer && paired.RoomTime == TimeSpan.Zero,
            "separate backup queue and writer contention from ACK waits");
        Check(BinaryPrimitives.ReadInt64BigEndian(empty) == 1L << 32, "expected one empty repair record");
        Console.WriteLine($"Backup: queue {timing.Queue.TotalMilliseconds:F1} ms, gate {timing.Writer.TotalMilliseconds:F1} ms, copy {timing.Copy.TotalMilliseconds:F1} ms");
        await Task.Delay(150, timeout.Token);
        await end.CancelAsync();
        await ObserveStopAsync(copies);
        try { await sampling; } catch (OperationCanceledException) when (end.IsCancellationRequested) { }
        Check(pulses.Length >= 12 && pulses.Length % 12 == 0 &&
            BinaryPrimitives.ReadInt64BigEndian(pulses.ToArray()) == 0xffff_fffcL, "framed relay probes");
    }
    var opening = new Session.VideoReceipts(true, direct) {
        RelayWindowEnabled = true, RelayRefreshEnabled = true, RequestKeyFrame = () => { }
    };
    // The first 3 Mb/s HEVC window filled before the phone's first receipt.
    foreach (int size in new[] { 35885, 5051, 2816, 2489, 1148, 1113, 6569, 8704, 9532 })
    {
        opening.Sending(Stopwatch.GetTimestamp() - Stopwatch.Frequency / 6, FrameCodec.Hevc420);
        opening.RecordSize(size);
    }
    elapsed.Restart();
    for (int i = 0; i < 2; i++)
    {
        Check(!await opening.WaitForRoomAsync(tx, 60, 3, null, timeout.Token), "allow a spaced opening probe");
        opening.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
        opening.RecordSize(6000);
    }
    slot = opening.WaitForRoomAsync(tx, 60, 3, null, timeout.Token).AsTask();
    Check(elapsed.ElapsedMilliseconds >= 50 && !slot.IsCompleted &&
        opening.Snapshot(FrameCodec.Hevc420, TimeSpan.Zero).ReceiptNumber == 0,
        "bound startup probes without crediting unsighted frames");
    opening.Received(11, true);
    Check(!await slot, "first cumulative receipt releases startup pacing");

    int refreshes = 0;
    var advancing = new Session.VideoReceipts(true, direct) {
        RelayWindowEnabled = true, RelayRefreshEnabled = true, RequestKeyFrame = () => refreshes++
    };
    for (uint i = 1; i <= 2; ++i)
    {
        advancing.Sending(Stopwatch.GetTimestamp() - Stopwatch.Frequency / 25, FrameCodec.Hevc420);
        advancing.RecordSize(3000);
        advancing.Received(i, true);
    }
    // A paced refresh alone can consume the 140 ms budget. A fresh ACK
    // lets its small successor through, but duplicate ACKs earn no credit.
    advancing.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
    advancing.RecordSize(56_000);
    Check(advancing.WaitForRoomAsync(tx, 60, 3, null, timeout.Token).IsCompletedSuccessfully,
        "one slot while cumulative HEVC feedback advances");
    advancing.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
    advancing.RecordSize(5000);
    advancing.Received(2, true);
    slot = advancing.WaitForRoomAsync(tx, 60, 3, null, timeout.Token).AsTask();
    Check(!slot.IsCompleted, "one ACK cannot unlock a second over-budget picture");
    advancing.Received(3, true);
    Check(!await slot, "resume after the refresh drains");
    advancing.RefreshIfBlocked();
    Check(refreshes == 0, "normal HEVC motion stays predictive");
    advancing.RefreshIfBlocked(true);
    advancing.RefreshIfBlocked(true);
    Check(refreshes == 1, "rate limit recovery keyframes after a long HEVC capture jump");
    advancing.Received(4, true);
    advancing.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
    advancing.RecordSize(36_545);
    Check(advancing.WaitForRoomAsync(tx, 60, 1, null, timeout.Token).IsCompletedSuccessfully,
        "one low-rate HEVC successor even when the refresh exceeds the extended byte budget");
    advancing.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
    advancing.RecordSize(4000);
    slot = advancing.WaitForRoomAsync(tx, 60, 1, null, timeout.Token).AsTask();
    Check(!slot.IsCompleted, "a paced refresh cannot open a second slot without new feedback");
    advancing.Received(5, true);
    Check(!await slot, "the next cumulative ACK clears the large picture");
    Console.WriteLine("PASS advancing HEVC feedback and bounded post-stall refresh");

    // The 6 Mb/s trace paused at eight pictures and 150 ms of wire data.
    int pauseRefreshes = 0;
    var pause = new Session.VideoReceipts(true, direct) {
        RelayWindowEnabled = true, RelayRefreshEnabled = true, RequestKeyFrame = () => pauseRefreshes++
    };
    for (uint id = 1; id <= 60; id++)
    {
        pause.Sending(Stopwatch.GetTimestamp() - Stopwatch.Frequency / 25, FrameCodec.Hevc420);
        pause.RecordSize(6000);
        pause.Received(id, true);
    }
    await Task.Delay(80);
    for (int i = 8; i > 0; --i)
    {
        pause.Sending(Stopwatch.GetTimestamp() - Stopwatch.Frequency * i / 60, FrameCodec.Hevc420);
        pause.RecordSize(14_100);
    }
    Check(pause.WaitForRoomAsync(tx, 60, 6, null, timeout.Token).IsCompletedSuccessfully,
        "a short ACK gap after timely delivery allows one HEVC successor");
    pause.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
    pause.RecordSize(12_500);
    pause.Received(60, true);
    elapsed.Restart();
    slot = pause.WaitForRoomAsync(tx, 60, 6, null, timeout.Token).AsTask();
    Check(!slot.IsCompleted, "a duplicate cannot spend the same ACK twice");
    Check(!await slot.WaitAsync(TimeSpan.FromMilliseconds(500)) && elapsed.ElapsedMilliseconds >= 15,
        "allow a spaced picture during a short high-rate feedback pause");
    pause.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
    // Including the next picture puts the second probe at 230 ms of data.
    pause.RecordSize(35_000);
    elapsed.Restart();
    Check(!await pause.WaitForRoomAsync(tx, 60, 6, null, timeout.Token).AsTask().WaitAsync(TimeSpan.FromMilliseconds(500))
        && elapsed.ElapsedMilliseconds >= 35, "space the second picture farther apart");
    pause.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
    pause.RecordSize(12_500);
    slot = pause.WaitForRoomAsync(tx, 60, 6, null, timeout.Token).AsTask();
    await Task.Delay(75);
    Check(!slot.IsCompleted, "silence cannot release a third high-rate probe");
    pause.Received(69, true);
    Check(!await slot, "new feedback releases the stalled motion group");
    pause.RefreshIfBlocked(true, 60);
    pause.Received(71, true);
    pause.RefreshIfBlocked(true, 69);
    Check(pauseRefreshes == 0, "keep the HEVC reference during a draining ACK batch and after it clears");
    for (int i = 0; i < 8; i++)
    {
        pause.Sending(Stopwatch.GetTimestamp() - Stopwatch.Frequency / 3, FrameCodec.Hevc420);
        pause.RecordSize(11_000);
    }
    slot = pause.WaitForRoomAsync(tx, 60, 4.5, null, timeout.Token).AsTask();
    Check(!slot.IsCompleted, "a long feedback outage cannot extend the send window");
    pause.Received(77, true);
    Check(!await slot, "resume after six of the eight outstanding pictures drain");
    pause.RefreshIfBlocked(previousReceipt: 71, drainWaitMs: 120);
    Check(pauseRefreshes == 0, "keep predicting after an ordinary ACK batch");
    pause.RefreshIfBlocked(previousReceipt: 71, drainWaitMs: 191);
    pause.RefreshIfBlocked(previousReceipt: 71, drainWaitMs: 191);
    Check(pauseRefreshes == 1, "bound the motion jump after a long wait with a single HEVC refresh");
    // A partial ACK during a 6 Mb/s stall leaves the next picture
    // past the normal age limit, but the group fits the byte budget.
    pause.Received(79, true);
    for (int i = 0; i < 9; ++i)
    {
        pause.Sending(Stopwatch.GetTimestamp() - Stopwatch.Frequency * (245 - i * 10) / 1000, FrameCodec.Hevc420);
        pause.RecordSize(9000);
    }
    slot = pause.WaitForRoomAsync(tx, 60, 6, null, timeout.Token).AsTask();
    Check(!slot.IsCompleted, "a stale group needs new feedback");
    pause.Received(80, true);
    Check(!await slot.WaitAsync(TimeSpan.FromMilliseconds(500)), "resume after a partial high-rate ACK");
    pause.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
    pause.RecordSize(9000);
    pause.Received(80, true);
    slot = pause.WaitForRoomAsync(tx, 60, 6, null, timeout.Token).AsTask();
    Check(!slot.IsCompleted, "a repeated ACK cannot reopen a stale group");
    pause.Received(89, true);
    Check(!await slot, "the remaining motion group drained");
    Console.WriteLine("PASS paced HEVC probes and predictive recovery after batched acknowledgments");

    // Picture 29130 stalled at 4.5 Mb/s with ten unacknowledged pictures.
    int stallRefreshes = 0;
    Session.VideoReceipts StalledWindow(int feedbackMs = 40, int ageMs = 333, int pictureBytes = 6000, int pending = 10)
    {
        var window = new Session.VideoReceipts(true, direct) {
            RelayWindowEnabled = true, RelayRefreshEnabled = true, RequestKeyFrame = () => stallRefreshes++
        };
        for (uint id = 1; id <= 60 + pending; id++)
        {
            window.Sending(Stopwatch.GetTimestamp() - Stopwatch.Frequency * (id <= 60 ? feedbackMs : ageMs) / 1000, FrameCodec.Hevc420);
            window.RecordSize(pictureBytes);
            if (id <= 60) window.Received(id, true);
        }
        return window;
    }
    // The replay showed a working video path with a brief loss of feedback.
    // Keep the decoder chain moving without retiring any missing pictures.
    var pacedWindow = StalledWindow();
    elapsed.Restart();
    Check(!await pacedWindow.WaitForRoomAsync(tx, 60, 4.5, null, timeout.Token) && elapsed.ElapsedMilliseconds >= 55 &&
        pacedWindow.LastRoomExit == Session.VideoReceipts.RoomExit.Probe && stallRefreshes == 0 &&
        pacedWindow.Snapshot(FrameCodec.Hevc420, TimeSpan.Zero).ReceiptNumber == 60,
        "a healthy path can send a budgeted successor without assuming a receipt");
    // Beyond the 800 ms successor budget, the single recovery IDR remains available.
    var stalledMotion = StalledWindow(ageMs: 800);
    elapsed.Restart();
    slot = stalledMotion.WaitForRoomAsync(tx, 60, 4.5, null, timeout.Token).AsTask();
    Check(!await slot.WaitAsync(TimeSpan.FromMilliseconds(700)) && elapsed.ElapsedMilliseconds is >= 100 and < 195 &&
        stalledMotion.LastRoomExit == Session.VideoReceipts.RoomExit.StallProbe && stallRefreshes == 1 &&
        stalledMotion.Snapshot(FrameCodec.Hevc420, TimeSpan.Zero).ReceiptNumber == 60,
        "a clear 40 ms route gets an earlier HEVC probe without acknowledging a missing group");
    stalledMotion.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420, stallKey: true);
    stalledMotion.RecordSize(24_097);
    stalledMotion.Received(60, true);
    slot = stalledMotion.WaitForRoomAsync(tx, 60, 4.5, null, timeout.Token).AsTask();
    await Task.Delay(230);
    Check(!slot.IsCompleted && stallRefreshes == 1, "a repeated receipt cannot renew the recovery probe");
    stalledMotion.Received(62, true);
    Check(!await slot.WaitAsync(TimeSpan.FromMilliseconds(150)) &&
        stalledMotion.Snapshot(FrameCodec.Hevc420, TimeSpan.Zero).ReceiptNumber == 62,
        "partial feedback releases a successor without retiring the missing references");
    stalledMotion.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
    stalledMotion.RecordSize(6000);
    stalledMotion.Received(62, true);
    slot = stalledMotion.WaitForRoomAsync(tx, 60, 4.5, null, timeout.Token).AsTask();
    Check(!slot.IsCompleted, "the same ACK cannot release a second successor");
    stalledMotion.Received(72, true);
    Check(!await slot && stalledMotion.LastRoomExit == Session.VideoReceipts.RoomExit.Ack,
        "real cumulative feedback drains the recovery probe");
    var resumedWindow = StalledWindow(ageMs: 800);
    slot = resumedWindow.WaitForRoomAsync(tx, 60, 4.5, null, timeout.Token).AsTask();
    resumedWindow.Received(60, true);
    Check(!slot.IsCompleted, "duplicate feedback cannot accelerate a stall probe");
    resumedWindow.Received(61, true);
    Check(!await slot.WaitAsync(TimeSpan.FromMilliseconds(150)) &&
        resumedWindow.LastRoomExit == Session.VideoReceipts.RoomExit.StallProbe && stallRefreshes == 2 &&
        resumedWindow.Snapshot(FrameCodec.Hevc420, TimeSpan.Zero).ReceiptNumber == 61,
        "an advancing ACK on a still-stale group releases one independent probe immediately");
    var partialWindow = StalledWindow(ageMs: 225);
    slot = partialWindow.WaitForRoomAsync(tx, 60, 4.5, null, timeout.Token).AsTask();
    partialWindow.Received(62, true);
    Check(!await slot && partialWindow.LastRoomExit == Session.VideoReceipts.RoomExit.Ack && stallRefreshes == 2,
        "a partial ACK at 4.5 Mb/s releases one budgeted successor without another probe");
    var slowWindow = StalledWindow(feedbackMs: 110, ageMs: 800);
    elapsed.Restart();
    Check(!await slowWindow.WaitForRoomAsync(tx, 60, 4.5, null, timeout.Token) && elapsed.ElapsedMilliseconds >= 180 &&
        stallRefreshes == 3, "a slow route retains the full HEVC recovery allowance");
    // #16850 waited 1156 ms with eleven pending pictures. A lost ACK
    // after the one recovery IDR must not leave the sender waiting for TLS.
    slowWindow.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420, stallKey: true);
    slowWindow.RecordSize(24_097);
    elapsed.Restart();
    Check(!await slowWindow.WaitForRoomAsync(tx, 60, 4, null, timeout.Token).AsTask().WaitAsync(TimeSpan.FromMilliseconds(600)) &&
        elapsed.ElapsedMilliseconds >= 250 && slowWindow.LastRoomExit == Session.VideoReceipts.RoomExit.Probe &&
        slowWindow.Snapshot(FrameCodec.Hevc420, TimeSpan.Zero).ReceiptNumber == 60 && stallRefreshes == 3,
        "a single spaced successor can elicit feedback without a new IDR or an implied ACK");
    slowWindow.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
    slowWindow.RecordSize(6000);
    slowWindow.Received(60, true);
    slot = slowWindow.WaitForRoomAsync(tx, 60, 4, null, timeout.Token).AsTask();
    await Task.Delay(320);
    Check(!slot.IsCompleted, "a duplicate ACK cannot renew the spaced successor");
    slowWindow.Received(72, true);
    Check(!await slot, "the recovery window still drains on real feedback");
    var probedWindow = StalledWindow(feedbackMs: 55, ageMs: 80);
    foreach (int bytes in new[] { 18000, 6000 })
    {
        Check(!await probedWindow.WaitForRoomAsync(tx, 60, 4, null, timeout.Token) &&
            probedWindow.LastRoomExit == Session.VideoReceipts.RoomExit.Probe, "space ordinary probes before a refresh");
        probedWindow.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
        probedWindow.RecordSize(bytes);
    }
    elapsed.Restart();
    Check(!await probedWindow.WaitForRoomAsync(tx, 60, 4, null, timeout.Token) &&
        elapsed.ElapsedMilliseconds >= 55 && stallRefreshes == 3 &&
        probedWindow.LastRoomExit == Session.VideoReceipts.RoomExit.Probe &&
        probedWindow.Snapshot(FrameCodec.Hevc420, TimeSpan.Zero).ReceiptNumber == 60,
        "extend a healthy motion group with a spaced successor while preserving the ACK");
    var fullWindow = StalledWindow(feedbackMs: 55, ageMs: 800);
    await Task.Delay(65);
    elapsed.Restart();
    Check(!await fullWindow.WaitForRoomAsync(tx, 60, 4, null, timeout.Token) &&
        elapsed.ElapsedMilliseconds is >= 65 and < 120 && stallRefreshes == 4 &&
        fullWindow.LastRoomExit == Session.VideoReceipts.RoomExit.StallProbe &&
        fullWindow.Snapshot(FrameCodec.Hevc420, TimeSpan.Zero).ReceiptNumber == 60,
        "credit ACK silence when the full HEVC window leaves no room for ordinary probes");
    var reducedWindow = StalledWindow();
    reducedWindow.Received(64, true);
    elapsed.Restart();
    Check(!await reducedWindow.WaitForRoomAsync(tx, 44, 1, null, timeout.Token).AsTask().WaitAsync(TimeSpan.FromMilliseconds(700)) &&
        elapsed.ElapsedMilliseconds >= 250 && reducedWindow.LastRoomExit == Session.VideoReceipts.RoomExit.Probe &&
        reducedWindow.Snapshot(FrameCodec.Hevc420, TimeSpan.Zero).ReceiptNumber == 64 && stallRefreshes == 4,
        "probe a blocked low-rate HEVC window without forcing a keyframe or advancing the ACK");
    // 110 ms feedback and the last paced probe left thirteen pending on the bench.
    var quietWindow = StalledWindow(feedbackMs: 110, ageMs: 800, pending: 13);
    quietWindow.RequestRepair(0);
    slot = quietWindow.WaitForRoomAsync(tx, 60, 4, null, timeout.Token).AsTask();
    direct.RepeatedArrival!(60);
    await Task.Delay(90, timeout.Token);
    quietWindow.Received(60, true);
    direct.RepeatedArrival(59);
    Check(!slot.IsCompleted, "early, stale and decoder duplicates do not open a quiet window");
    direct.RepeatedArrival(60);
    Check(!await slot.WaitAsync(TimeSpan.FromMilliseconds(75)) && stallRefreshes == 5 &&
        quietWindow.LastRoomExit == Session.VideoReceipts.RoomExit.StallProbe &&
        quietWindow.Snapshot(FrameCodec.Hevc420, TimeSpan.Zero).ReceiptNumber == 60 &&
        !quietWindow.RecentProgress, "a late arrival repeat spends only the reserved IDR, without advancing feedback");
    Console.WriteLine("PASS adaptive HEVC recovery and send-window wake reasons at 4.5 Mb/s");

    var fastWindow = StalledWindow(pictureBytes: 20_000);
    fastWindow.RequestRepair(0);
    slot = fastWindow.WaitForRoomAsync(tx, 60, 10, null, timeout.Token).AsTask();
    await Task.Delay(90, timeout.Token);
    Check(!slot.IsCompleted, "ordinary high-rate traffic keeps the original cap");
    direct.RepeatedArrival!(60);
    Check(!await slot.WaitAsync(TimeSpan.FromMilliseconds(100)) && stallRefreshes == 6 &&
        fastWindow.LastRoomExit == Session.VideoReceipts.RoomExit.StallProbe,
        "a confirmed high-rate stall retains room for one independent picture");
    var overBudget = StalledWindow(pictureBytes: 24_000);
    overBudget.RequestRepair(0);
    await Task.Delay(90, timeout.Token);
    direct.RepeatedArrival!(60);
    slot = overBudget.WaitForRoomAsync(tx, 60, 10, null, timeout.Token).AsTask();
    await Task.Delay(20, timeout.Token);
    Check(!slot.IsCompleted && stallRefreshes == 6, "a repeat cannot exceed the recovery budget");
    overBudget.Received(70, true);
    Check(!await slot, "real progress opens the high-rate window");
    Console.WriteLine("PASS bounded high-rate HEVC recovery after a repeated arrival");

    var group = new Session.VideoReceipts(true, direct) {
        RelayWindowEnabled = true, RelayRefreshEnabled = true, RequestKeyFrame = () => { }
    };
    for (uint i = 1; i <= 2; ++i)
    {
        group.Sending(Stopwatch.GetTimestamp() - Stopwatch.Frequency / 25, FrameCodec.Hevc420);
        group.RecordSize(2800);
        group.Received(i, true);
    }
    // Eight small pictures at 1.25 Mb/s fill the normal byte window.
    for (int i = 8; i > 0; --i)
    {
        group.Sending(Stopwatch.GetTimestamp() - Stopwatch.Frequency * i / 60, FrameCodec.Hevc420);
        group.RecordSize(2800);
    }
    Check(group.WaitForRoomAsync(tx, 60, 1.25, null, timeout.Token).IsCompletedSuccessfully,
        "advancing feedback pays for the first HEVC successor");
    group.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
    group.RecordSize(2800);
    elapsed.Restart();
    Check(!await group.WaitForRoomAsync(tx, 60, 1.25, null, timeout.Token).AsTask().WaitAsync(TimeSpan.FromMilliseconds(500))
        && elapsed.ElapsedMilliseconds >= 15, "pace the HEVC probe after a group of small pictures");
    group.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
    group.RecordSize(2800);
    slot = group.WaitForRoomAsync(tx, 60, 1.25, null, timeout.Token).AsTask();
    Check(!slot.IsCompleted && group.Snapshot(FrameCodec.Hevc420, TimeSpan.Zero).ReceiptNumber == 2,
        "probing cannot acknowledge a picture or open the window indefinitely");
    group.Received(10, true);
    Check(!await slot, "cumulative feedback drains the group");
    // The ACK advances but the next six small pictures are already old.
    for (int i = 6; i > 0; --i)
    {
        group.Sending(Stopwatch.GetTimestamp() - Stopwatch.Frequency * (150 + 15 * i) / 1000, FrameCodec.Hevc420);
        group.RecordSize(1500);
    }
    group.Received(12, true);
    elapsed.Restart();
    Check(!await group.WaitForRoomAsync(tx, 60, 1, null, timeout.Token).AsTask().WaitAsync(TimeSpan.FromMilliseconds(500))
        && elapsed.ElapsedMilliseconds >= 15, "probe a stale HEVC group with byte headroom after feedback resumes");
    group.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
    group.RecordSize(1500);
    group.Received(12, true);
    slot = group.WaitForRoomAsync(tx, 60, 1, null, timeout.Token).AsTask();
    await Task.Delay(65);
    Check(!slot.IsCompleted, "duplicate feedback cannot unlock a second stale group probe");
    group.Received(19, true);
    Check(!await slot, "full feedback clears the stale group");
    // The last ACK arrived before the radio went quiet. A second
    // small successor can fit, but no third without new feedback.
    await Task.Delay(125);
    for (int i = 8; i > 0; --i)
    {
        group.Sending(Stopwatch.GetTimestamp() - Stopwatch.Frequency * i / 60, FrameCodec.Hevc420);
        group.RecordSize(3500);
    }
    elapsed.Restart();
    Check(!await group.WaitForRoomAsync(tx, 60, 1.5, null, timeout.Token).AsTask().WaitAsync(TimeSpan.FromMilliseconds(500))
        && elapsed.ElapsedMilliseconds >= 15, "probe once when low-rate feedback pauses with byte headroom");
    group.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
    group.RecordSize(3100);
    elapsed.Restart();
    Check(!await group.WaitForRoomAsync(tx, 60, 1.5, null, timeout.Token).AsTask().WaitAsync(TimeSpan.FromMilliseconds(500))
        && elapsed.ElapsedMilliseconds >= 35, "space a second small HEVC probe during a short ACK blackout");
    group.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
    group.RecordSize(3100);
    slot = group.WaitForRoomAsync(tx, 60, 1.5, null, timeout.Token).AsTask();
    await Task.Delay(90);
    Check(!slot.IsCompleted, "a silent route cannot grant a third group probe");
    group.Received(29, true);
    Check(!await slot, "cumulative feedback clears the low-rate probe");

    for (int i = 7; i > 0; --i)
    {
        group.Sending(Stopwatch.GetTimestamp() - Stopwatch.Frequency * i / 45, FrameCodec.Hevc420);
        group.RecordSize(2500);
    }
    elapsed.Restart();
    Check(!await group.WaitForRoomAsync(tx, 45, 1, null, timeout.Token).AsTask().WaitAsync(TimeSpan.FromMilliseconds(500))
        && elapsed.ElapsedMilliseconds >= 15, "allow one spaced HEVC successor at reduced cadence");
    group.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
    group.RecordSize(2500);
    slot = group.WaitForRoomAsync(tx, 45, 1, null, timeout.Token).AsTask();
    await Task.Delay(65);
    Check(!slot.IsCompleted, "reduced cadence cannot probe twice without feedback");
    group.Received(37, true);
    Check(!await slot, "feedback releases the reduced cadence window");

    for (int i = 6; i > 0; --i)
    {
        group.Sending(Stopwatch.GetTimestamp() - Stopwatch.Frequency * i / 40, FrameCodec.Hevc420);
        group.RecordSize(1500);
    }
    elapsed.Restart();
    Check(!await group.WaitForRoomAsync(tx, 40, 1, null, timeout.Token).AsTask().WaitAsync(TimeSpan.FromMilliseconds(500))
        && elapsed.ElapsedMilliseconds is >= 15 and < 160 && group.LastRoomExit == Session.VideoReceipts.RoomExit.Probe,
        "probe six small HEVC pictures at 40 fps before the delayed feedback timeout");

    var primary = new Session.VideoReceipts(true, null) {
        AndroidVideoRequested = true, RelayWindowEnabled = true, RelayRefreshEnabled = true,
        RequestKeyFrame = () => throw new Exception("an ACK pause must keep the HEVC reference chain")
    };
    for (uint i = 1; i <= 120; ++i)
    {
        primary.Sending(Stopwatch.GetTimestamp() - Stopwatch.Frequency / 25, FrameCodec.Hevc420);
        primary.RecordSize(2000);
        primary.Received(i);
    }
    primary.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
    primary.RecordSize(37000);
    for (int i = 0; i < 2; ++i)
    {
        Check(!await primary.WaitForRoomAsync(tx, 120, 4, null, timeout.Token).AsTask().WaitAsync(TimeSpan.FromMilliseconds(500))
            && primary.LastRoomExit == Session.VideoReceipts.RoomExit.Probe, "pace initial relay video through batched feedback");
        primary.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
        primary.RecordSize(2000);
    }
    slot = primary.WaitForRoomAsync(tx, 120, 4, null, timeout.Token).AsTask();
    Check(!slot.IsCompleted, "bound initial relay successors without ACKs");
    primary.Received(123);
    Check(!await slot, "initial relay resumes on cumulative ACK");

    using var retry = new DirectRetry();
    bool? localBudget = null;
    var detour = new Session.VideoReceipts(true, null) {
        SetLocalVideo = local => localBudget = local,
        Retry = retry, RelayWindowEnabled = true, RelayRefreshEnabled = true, RequestKeyFrame = () => { }
    };
    detour.EnablePathTiming();
    Check(detour.PathTiming.Task.IsCompletedSuccessfully, "report timing before a UDP retry succeeds");
    using var freshRoute = new DirectVideo(new UdpClient(), RandomNumberGenerator.GetBytes(32)) { VerifiedLocal = true };
    detour.Attach(freshRoute);
    Check(localBudget is null, "a suspended LAN candidate must not raise the relay bitrate");
    Check(freshRoute.PathTiming, "apply negotiated feedback to a route attached after relay startup");
    for (uint i = 1; i <= 2; ++i)
    {
        detour.Sending(Stopwatch.GetTimestamp() - Stopwatch.Frequency / 20, FrameCodec.Hevc420);
        detour.RecordSize(2000);
        detour.Received(i);
    }
    detour.Sending(Stopwatch.GetTimestamp() - Stopwatch.Frequency / 9, FrameCodec.Hevc420);
    detour.RecordSize(16000);
    Check(detour.WaitForRoomAsync(tx, 60, 1.5, null, timeout.Token).IsCompletedSuccessfully,
        "a progressing relay can continue past its normal age limit");
    detour.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
    detour.RecordSize(2000);
    detour.Received(2);
    slot = detour.WaitForRoomAsync(tx, 60, 1.5, null, timeout.Token).AsTask();
    Check(!slot.IsCompleted, "do not reuse the same relay receipt");
    detour.Received(4);
    Check(!await slot, "a new relay receipt drains the queue");
    detour.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
    detour.RecordSize(1200);
    detour.RequestUdp(4);
    Check(detour.CaptureRouteRefresh(() => throw new Exception("unnecessary keyframe"), 1.5) is null,
        "a short ordered relay tail needs no second reference on return");
    Check(localBudget == true, "apply the verified LAN budget before the first direct frame");

    // Picture 4294 alone cost 168467 bytes before parity. If a forced
    // restart fails, the previous receipt can still advance ordered replay.
    using var burst = new DirectVideo(source, RandomNumberGenerator.GetBytes(32));
    var replayWindow = new Session.VideoReceipts(true, burst) {
        RelayWindowEnabled = true, RelayRefreshEnabled = true, RequestKeyFrame = () => { }
    };
    foreach (int size in new[] { 1500, 168467 })
    {
        replayWindow.Sending(Stopwatch.GetTimestamp() - Stopwatch.Frequency / 2, FrameCodec.Hevc420);
        await burst.SendAsync(new byte[24], new byte[size], 60, timeout.Token);
        replayWindow.RecordSize(burst.LastPictureBytes);
    }
    Check(burst.HasReplayBacklog(2, 0, 6) && !burst.HasReplayBacklog(1, 0b10, 6),
        "price an oversized HEVC replay only when the viewer needs it");
    replayWindow.RequestRelay(1, 0);
    var readReplay = rx.ReadExactlyAsync(new byte[1500 + 168467 + 48], timeout.Token);
    await replayWindow.SwitchRouteAsync(tx, timeout.Token, restart: false);
    await readReplay;
    burst.TakeWireBytes();
    await burst.RepairAsync(2, DirectVideo.HandoffRepair, timeout.Token);
    Check(burst.TakeWireBytes() == 0, "ignore a handoff repair for a later picture");
    await burst.RepairAsync(1, DirectVideo.HandoffRepair, timeout.Token);
    await burst.RepairAsync(1, DirectVideo.HandoffRepair, timeout.Token);
    Check(burst.TakeWireBytes() == 1500 + 24 + 2 * 28 && burst.SuspendedAfter == 2 &&
          replayWindow.Snapshot(FrameCodec.Hevc420, TimeSpan.Zero).ReceiptNumber == 0,
        "one small UDP handoff repair without advancing the sequence or receipts");
    slot = replayWindow.WaitForRoomAsync(tx, 60, 6, null, timeout.Token).AsTask();
    Check(!slot.IsCompleted, "an unacknowledged replay stays bounded");
    replayWindow.Received(1, true);
    Check(!await slot.WaitAsync(TimeSpan.FromMilliseconds(500)), "allow one successor behind the oversized replay");
    replayWindow.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
    replayWindow.RecordSize(5000);
    replayWindow.Received(1);
    slot = replayWindow.WaitForRoomAsync(tx, 60, 6, null, timeout.Token).AsTask();
    Check(!slot.IsCompleted, "a duplicate receipt cannot extend the oversized replay");
    replayWindow.Received(2);
    Check(!await slot, "resume after the large picture arrives");
    Console.WriteLine("PASS HEVC replay budget and progress behind a large picture");

    // #2665 blocked nine later pictures. Ordered arrivals then caught up
    // during the relay request, leaving one delta and the new UDP IDR.
    using var hole = new DirectVideo(source, RandomNumberGenerator.GetBytes(32)) { VerifiedLocal = true };
    int forced = 0;
    var handoff = new Session.VideoReceipts(true, hole) {
        SetLocalVideo = local => localBudget = local,
        RelayWindowEnabled = true, RelayRefreshEnabled = true, RequestKeyFrame = () => forced++
    };
    handoff.RequestRepair(0);
    for (uint i = 1; i <= 11; ++i)
    {
        handoff.Sending(Stopwatch.GetTimestamp() - Stopwatch.Frequency / 3, FrameCodec.Hevc420);
        await hole.SendAsync(new byte[24], new byte[i == 11 ? 4759 : 2732], 60, timeout.Token);
        handoff.RecordSize(hole.LastPictureBytes);
    }
    handoff.Received(1, true);
    await hole.RepairAsync(3, DirectVideo.BufferedPicture, timeout.Token);
    await hole.RepairAsync(3, DirectVideo.BufferedPicture, timeout.Token);
    slot = handoff.WaitForRoomAsync(tx, 60, 1.25, null, timeout.Token).AsTask();
    Check(!slot.IsCompleted, "one reordered picture cannot force a restart");
    await hole.RepairAsync(4, DirectVideo.BufferedPicture, timeout.Token);
    Check(!await slot.WaitAsync(TimeSpan.FromMilliseconds(500)), "open the reserved slot on a confirmed hole");
    handoff.RefreshIfBlocked();
    Check(forced == 1 && handoff.Snapshot(FrameCodec.Hevc420, TimeSpan.Zero).ReceiptNumber == 1,
        "recover a stale HEVC reference without an explicit refresh request or a fabricated receipt");
    handoff.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
    await hole.SendAsync(new byte[24], new byte[17390], 60, timeout.Token, independent: true);
    handoff.RecordSize(hole.LastPictureBytes);
    handoff.RequestRelay(2, 0);
    handoff.Received(10, true);
    Check(handoff.CaptureRouteRefresh(() => throw new Exception("duplicate IDR"), 1.25) is null,
        "late ordered receipts leave a short replay instead of a second keyframe");
    Check(localBudget == false, "leave LAN quality before encoding a relay successor");
    await handoff.SwitchRouteAsync(tx, timeout.Token, restart: false);
    byte[] tailReplay = new byte[9 * 8 + 4759 + 17390 + 48];
    await rx.ReadExactlyAsync(tailReplay, timeout.Token);
    Check(Enumerable.Range(0, 9).All(i => BinaryPrimitives.ReadInt64BigEndian(tailReplay.AsSpan(i * 8)) == 0xffff_fffeL)
        && tailReplay[72] == 0, "skip already consumed records while preserving relay numbering");
    Check(!await handoff.WaitForRoomAsync(tx, 60, 1.25, null, timeout.Token).AsTask().WaitAsync(TimeSpan.FromMilliseconds(500)),
        "a replayed tail can send a successor despite old UDP timestamps");
    Console.WriteLine("PASS HEVC recovery on selective progress and late arrivals during handoff");

    var restart = new Session.VideoReceipts(true, blocked) {
        RelayWindowEnabled = true, RelayRefreshEnabled = true, RequestKeyFrame = () => { }
    };
    for (int i = 0; i < 8; ++i) restart.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
    restart.RequestRepair(0);
    restart.RequestRelay(1, 0);
    await restart.SwitchRouteAsync(tx, timeout.Token, restart: true);
    foreach (int bytes in new[] { 16_200, 9400 })
    {
        restart.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
        restart.RecordSize(bytes);
    }
    elapsed.Restart();
    foreach (int bytes in new[] { 3200, 1200, 1200 })
    {
        Check(!await restart.WaitForRoomAsync(tx, 60, 1, null, timeout.Token).AsTask().WaitAsync(TimeSpan.FromMilliseconds(500)),
            "allow a small paced successor while the first relay receipt is delayed");
        restart.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
        restart.RecordSize(bytes);
    }
    Check(elapsed.ElapsedMilliseconds >= 100, "space the three relay probes instead of sending them together");
    restart.Received(8, true);
    slot = restart.WaitForRoomAsync(tx, 60, 1, null, timeout.Token).AsTask();
    await Task.Delay(90);
    Check(!slot.IsCompleted, "an old UDP receipt cannot renew the relay probe");
    await blocked.RepairAsync(7, DirectVideo.ReturnRequest, timeout.Token);
    Check(!slot.IsCompleted && blocked.SuspendedAfter == 8, "ignore a stale detour boundary");
    await blocked.RepairAsync(8, DirectVideo.ReturnRequest, timeout.Token);
    Check(await slot.WaitAsync(TimeSpan.FromMilliseconds(500)), "wake the stalled relay before its first ACK");
    var fresh = restart.CaptureRouteRefresh(() => new VideoFrame(FrameCodec.Hevc420,
        Convert.FromHexString("000001400101000001420101000001440101000001260101")), 1.25);
    Check(fresh is { } hevcReturn && DirectVideo.Independent(hevcReturn), "request an independent HEVC return");
    var switchMarker = await restart.SwitchRouteAsync(tx, timeout.Token, restart: true);
    Check(switchMarker is not null && BinaryPrimitives.ReadUInt32BigEndian(switchMarker.AsSpan(4)) == 14 &&
          restart.Snapshot(FrameCodec.Hevc420, TimeSpan.Zero).ReceiptNumber == 8 && blocked.SuspendedAfter == 0,
          "defer the ordered marker without acknowledging any stale frames");
    restart.Received(13, true);
    Check(!await restart.WaitForRoomAsync(tx, 60, 1, null, timeout.Token), "late feedback leaves the sender on UDP");
    Console.WriteLine("PASS bounded HEVC probes on a delayed mobile route");

    // #35164 and #35573 waited behind five or six relay pictures. No
    // receipt for the new relay leg had reached Windows before UDP won.
    foreach (var (pending, rate) in new[] { (5, 3.0), (6, 1.75) })
    {
        using var path = new DirectVideo(source, RandomNumberGenerator.GetBytes(32));
        var gap = new Session.VideoReceipts(true, path) {
            RelayWindowEnabled = true, RelayRefreshEnabled = true, RequestKeyFrame = () => { }
        };
        for (uint id = 1; id <= 64; ++id)
            gap.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
        gap.Received(60, true);
        path.ResumeDirect(64);
        gap.RequestRelay(61, 0);
        await gap.SwitchRouteAsync(tx, timeout.Token, restart: true);
        for (int i = 0; i < pending; ++i)
        {
            gap.Sending(Stopwatch.GetTimestamp() - Stopwatch.Frequency, FrameCodec.Hevc420);
            gap.RecordSize(i == 0 ? 16_000 : 2400);
        }
        elapsed.Restart();
        Check(!await gap.WaitForRoomAsync(tx, 60, rate, null, timeout.Token).AsTask().WaitAsync(TimeSpan.FromMilliseconds(600))
              && elapsed.ElapsedMilliseconds is >= 65 and < 240 && gap.LastRoomExit == Session.VideoReceipts.RoomExit.Probe &&
              gap.Snapshot(FrameCodec.Hevc420, TimeSpan.Zero).ReceiptNumber == 60, "one spaced pre-ACK relay successor");
        gap.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
        gap.RecordSize(1200);
        gap.Received(64, true);
        slot = gap.WaitForRoomAsync(tx, 60, rate, null, timeout.Token).AsTask();
        if (pending == 5) await Task.Delay(320, timeout.Token);
        Check(!slot.IsCompleted, "old UDP receipts cannot renew relay credit");
        gap.Received((uint)(65 + pending), true);
        Check(!await slot && gap.LastRoomExit == Session.VideoReceipts.RoomExit.Ack, "a real receipt reopens the relay");
    }
    Console.WriteLine("PASS bounded HEVC recovery before the first relay receipt");

    // #2757 and #2825 followed a run of small packets at 1 Mb/s. Only
    // the second case is close to the wire budget, including parity.
    foreach (var (id, priorBytes, payload) in new[] {
        (2757u, new[] { 702, 743, 895, 661, 607, 773, 718, 855, 867 }, 9087),
        (2825u, new[] { 1919, 702, 1029, 1197, 1076, 2754, 5011 }, 11011)
    })
    {
        using var stream = new DirectVideo(source, RandomNumberGenerator.GetBytes(32));
        uint pending = (uint)priorBytes.Length;
        stream.ResumeDirect(id - pending - 1);
        foreach (int bytes in priorBytes)
        {
            int parts = (bytes + 1199) / 1200;
            await stream.SendAsync(new byte[24], new byte[bytes - 24 - 28 * parts], 60, timeout.Token);
        }
        var paced = await stream.SendAsync(new byte[24], new byte[payload], 60, timeout.Token,
            pending: pending, hevc: true, targetMbps: 1, recentProgress: true);
        // Keep the pending count constant but replace another small
        // picture with motion so both groups exceed 27,500 bytes.
        await stream.SendAsync(new byte[24], new byte[6000], 60, timeout.Token);
        var full = await stream.SendAsync(new byte[24], new byte[payload], 60, timeout.Token,
            pending: pending, hevc: true, targetMbps: 1, recentProgress: true);
        Check(paced.TotalMilliseconds <= 34 && full.TotalMilliseconds > 50,
            "shorten low-rate HEVC writes only while the outstanding bytes fit");
        Console.WriteLine($"PASS HEVC #{id} pacing {paced.TotalMilliseconds:F1} ms, full queue {full.TotalMilliseconds:F1} ms");
    }
}

{
    var idr = new VideoFrame(FrameCodec.H264, new byte[] {0,0,0,1,0x67,1,0,0,1,0x68,2,0,0,1,0x65,3});
    Check(DirectVideo.Independent(idr) && !DirectVideo.Independent(idr with { Data = idr.Data[6..] }) &&
          !DirectVideo.Independent(new VideoFrame(FrameCodec.H264, new byte[] {0,0,1,0x41,2})),
        "A relay jump requires parameter sets followed by an IDR");
}

{
    // Ordinary ten-part pictures previously went out in a single burst.
    var motion = new DirectVideo.PacketPacer(11, 60);
    var elapsed = TimeSpan.Zero;
    for (int i = 1; i < 11; ++i)
    {
        var delay = motion.NextDelay(elapsed);
        Check(delay > TimeSpan.Zero, "space every data and parity packet");
        elapsed += delay;
    }
    Check(elapsed.TotalMilliseconds is >= 4 and <= 7, "bound the motion frame send budget");
    // Simulate a timer that wakes only on millisecond boundaries.
    const int fragments = 469;
    var pacer = new DirectVideo.PacketPacer(fragments, 60);
    elapsed = TimeSpan.Zero;
    for (int i = 1; i < fragments; ++i)
    {
        var delay = pacer.NextDelay(elapsed);
        elapsed += TimeSpan.FromMilliseconds(Math.Ceiling(delay.TotalMilliseconds));
    }
    Check(elapsed.TotalMilliseconds is >= 6 and <= 7, "large UDP refresh must be spread across its frame budget");
    var opening = new DirectVideo.PacketPacer(171, 60, opening: true);
    elapsed = TimeSpan.Zero;
    for (int i = 1; i < 171; i++) elapsed += opening.NextDelay(elapsed);
    Check(elapsed.TotalMilliseconds is >= 79 and <= 80, "pace the first desktop picture separately from normal motion");
    var swipeBurst = new DirectVideo.PacketPacer(36, 120, wireBytes: 42_157, targetMbps: 3, fastScroll: true);
    elapsed = TimeSpan.Zero;
    for (int i = 1; i < 36; ++i) elapsed += swipeBurst.NextDelay(elapsed);
    Check(elapsed.TotalMilliseconds is > 9 and < 10, "spread a healthy 4K scroll burst without blocking capture for 80 ms");
    foreach (bool onLan in new[] { false, true })
    {
        var swipeTrain = new DirectVideo.PacketPacer(24, 120, wireBytes: 28_000, targetMbps: 36,
            fastScroll: true, localVideo: onLan);
        elapsed = TimeSpan.Zero;
        for (int i = 1; i < 24; ++i) elapsed += swipeTrain.NextDelay(elapsed);
        Check(Math.Abs(elapsed.TotalMilliseconds - (onLan ? 2.083 : 3.333)) < .01,
            "only shorten the healthy 4K120 packet train on verified LAN video");
    }
    var pressuredTrain = new DirectVideo.PacketPacer(24, 120, wireBytes: 28_000, targetMbps: 36,
        fastScroll: true, localVideo: true, queueGrowing: true);
    elapsed = TimeSpan.Zero;
    for (int i = 1; i < 24; ++i) elapsed += pressuredTrain.NextDelay(elapsed);
    Check(Math.Abs(elapsed.TotalMilliseconds - 5) < .01, "a growing LAN queue overrides fast scrolling");
    foreach (var (mbps, spanMs) in new[] { (3, 80.0), (8, 42.157) })
    {
        var refresh = new DirectVideo.PacketPacer(36, 60, wireBytes: 42_157, targetMbps: mbps, independent: true);
        elapsed = TimeSpan.Zero;
        for (int i = 1; i < 36; i++) elapsed += refresh.NextDelay(elapsed);
        Check(Math.Abs(elapsed.TotalMilliseconds - spanMs) < 0.01, "pace recovery bytes at the target within the stall limit");
    }
    var small = new DirectVideo.PacketPacer(5, 60, wireBytes: 4422, targetMbps: 2);
    elapsed = TimeSpan.Zero;
    for (int i = 1; i < 5; i++) elapsed += small.NextDelay(elapsed);
    Check(elapsed.TotalMilliseconds is > 3 and < 3.1, "small excess traffic adds only its own wire time");
    // Encrypted motion bursts seen after a stalled mobile receiver caught up.
    foreach (var (packets, bytes) in new[] { (104, 124794), (61, 72579) })
    {
        var burst = new DirectVideo.PacketPacer(packets, 45, wireBytes: bytes, targetMbps: 2);
        elapsed = TimeSpan.Zero;
        for (int i = 1; i < packets; i++) elapsed += burst.NextDelay(elapsed);
        Check(elapsed.TotalMilliseconds is >= 79 and <= 80, "pace oversized predictive pictures within the stall limit");
    }
    var late = TimeSpan.FromMilliseconds(25);
    var stalled = new DirectVideo.PacketPacer(fragments, 60);
    stalled.NextDelay(late);
    Check(stalled.NextDelay(late) > TimeSpan.Zero, "a late wake must not release the entire remaining picture");
    var smooth = new DirectVideo.PacketPacer(11, 60, wireBytes: 10_500, targetMbps: 6, steadyHevc: true);
    elapsed = smooth.NextDelay(TimeSpan.Zero) + TimeSpan.FromMilliseconds(2);
    for (int i = 2; i < 11; i++)
    {
        var next = smooth.NextDelay(elapsed);
        Check(next >= TimeSpan.FromMicroseconds(250), "keep motion packets separated after a late wake");
        elapsed += next;
    }
    Check(elapsed.TotalMilliseconds <= 6.1, "recover part of a late wake within the same picture");
    Console.WriteLine("PASS UDP packet pacing for motion, parity and large refreshes with timer overshoot");
}

{
    // Force a partial supplemental tile over budget beside a flat UI tile.
    const int width = 90, height = 7;
    var image = new byte[width * height * 4];
    var expected = new byte[image.Length];
    var random = new Random(7);
    for (int y = 0; y < height; ++y)
    {
        int row = y * width * 4;
        image.AsSpan(row, 64 * 4).Fill(255);
        expected.AsSpan(row, 64 * 4).Fill(255);
        random.NextBytes(image.AsSpan(row + 64 * 4, (width - 64) * 4));
    }
    image[64 * 4 + 3] = 254;
    var packet = new byte[128];
    int size = StillText.Compress(image, width, packet);
    Check(size > 0 && System.IO.Compression.BrotliDecoder.TryDecompress(packet.AsSpan(0, size), image, out int n)
        && n == image.Length && image.AsSpan().SequenceEqual(expected), "preserve small palettes when text exceeds budget");
    Console.WriteLine("PASS bounded still image keeps the original exact tiles");
}

var gpuPolicy = new VideoAdaptation(VideoProfile.Choices[3]);
Feed(gpuPolicy, FrameCodec.H264, TimeSpan.FromMilliseconds(1), 2, 36);
Check(gpuPolicy.BitrateMbps > VideoAdaptation.InitialBitrateMbps, "clear link increases H.264 quality");
var beforePressure = gpuPolicy.BitrateMbps;
Feed(gpuPolicy, FrameCodec.H264, TimeSpan.FromMilliseconds(1), 12, 12);
Check(gpuPolicy.BitrateMbps < beforePressure, "viewer backlog reduces bitrate even when socket writes are fast");
Feed(gpuPolicy, FrameCodec.H264, TimeSpan.FromMilliseconds(25), 12, 24);
Check(gpuPolicy.FramesPerSecond < 30, "sustained pressure reduces capture rate");
int beforeRecovery = gpuPolicy.FramesPerSecond;
Feed(gpuPolicy, FrameCodec.H264, TimeSpan.FromMilliseconds(1), null, 36);
Check(gpuPolicy.FramesPerSecond > beforeRecovery, "clear delivery restores frame rate without viewer telemetry");

var fixedBitrate = new VideoAdaptation(VideoProfile.Choices[3]);
fixedBitrate.UseFrameRateOnly();
Feed(fixedBitrate, FrameCodec.H264, TimeSpan.FromMilliseconds(30), null, 12);
Check(fixedBitrate.BitrateMbps == VideoAdaptation.InitialBitrateMbps && fixedBitrate.FramesPerSecond < 30,
    "fixed hardware bitrate still adapts frame rate");
var jpegPolicy = new VideoAdaptation(VideoProfile.Choices[2]);
Feed(jpegPolicy, FrameCodec.Jpeg, TimeSpan.FromMilliseconds(35), 8, 12);
Check(jpegPolicy.JpegQuality < VideoProfile.Choices[2].JpegQuality, "JPEG quality responds to congestion");
Feed(jpegPolicy, FrameCodec.Jpeg, TimeSpan.FromMilliseconds(1), 0, 36);
Check(jpegPolicy.JpegQuality > 81, "JPEG quality recovers on clear delivery");
Feed(jpegPolicy, FrameCodec.Jpeg, TimeSpan.FromMilliseconds(1), 0, 600);
Check(jpegPolicy.JpegQuality == 92 && jpegPolicy.FramesPerSecond == 20, "JPEG respects profile caps");
Console.WriteLine("PASS adaptive quality backs off, recovers gradually, and respects codec limits");

var delayed = new VideoAdaptation(VideoProfile.Choices[3]);
for (int i = 0; i < 12; i++)
    delayed.Observe(new VideoDelivery(FrameCodec.H264, TimeSpan.FromMilliseconds(1), 2, TimeSpan.FromMilliseconds(120)));
Check(delayed.BitrateMbps < VideoAdaptation.InitialBitrateMbps, "slow frame receipts can signal pressure before the queue grows");
Console.WriteLine("PASS adaptive video detects slow viewer receipts");

var relayPolicy = new VideoAdaptation(VideoProfile.Choices[4], internet: true);
relayPolicy.EncoderStarted(5, true);
var longRoute = new VideoDelivery(FrameCodec.Hevc420, TimeSpan.FromMilliseconds(1), 15, TimeSpan.FromMilliseconds(220))
    { BaselineReceiptTime = TimeSpan.FromMilliseconds(200), PictureBytes = 10_000 };
for (int i = 0; i < 120; i++) relayPolicy.Observe(longRoute with { PictureBytes = 100 });
Check(relayPolicy.FramesPerSecond == 60 && relayPolicy.BitrateMbps == 5, "steady Internet delay and idle pictures leave the cap alone");
for (int i = 0; i < 120; i++) relayPolicy.Observe(longRoute);
Check(relayPolicy.BitrateMbps > 5, "sustained delivery raises Internet quality");
for (int i = 0; i < 24; i++) relayPolicy.Observe(longRoute with { ReceiptTime = TimeSpan.FromMilliseconds(440) });
Check(relayPolicy.BitrateMbps == 3 && relayPolicy.FramesPerSecond == 60, "rising delay cuts Internet bitrate first");
Console.WriteLine("PASS Internet adaptation distinguishes steady delay from queue growth");

var mobile = new VideoAdaptation(VideoProfile.Choices[4], internet: true);
mobile.EncoderStarted(5, true);
var clearRoute = longRoute with { Codec = FrameCodec.H264, PendingFrames = 4,
    ReceiptTime = TimeSpan.FromMilliseconds(53), BaselineReceiptTime = TimeSpan.FromMilliseconds(42) };
for (int i = 0; i < 24; i++) mobile.Observe(clearRoute with {
    ReceiptNumber = 7, ReceiptTime = TimeSpan.FromMilliseconds(400), WaitedForRoom = i == 0 });
Check(mobile.BitrateMbps == 5 && mobile.FramesPerSecond == 60, "one delayed receipt cannot keep reducing quality");
for (int i = 0; i < 24; i++) mobile.Observe(clearRoute with { WaitedForRoom = i % 3 == 0 });
Check(mobile.BitrateMbps == 3 && mobile.FramesPerSecond == 60, "sustained pressure reduces bitrate first");
for (int i = 0; i < 36; i++) mobile.Observe(clearRoute with { WaitedForRoom = i % 3 == 0 });
Check(mobile.BitrateMbps == 3 && mobile.FramesPerSecond == 45, "repeated full windows cut bitrate before reducing cadence");
for (int i = 0; i < 24; i++) mobile.Observe(clearRoute);
Check(mobile.FramesPerSecond == 60 && mobile.BitrateMbps == 3, "restore motion before increasing bitrate");
for (int i = 0; i < 120; i++) mobile.Observe(clearRoute);
Check(mobile.BitrateMbps == 4, "probe capacity gradually after a stall");
mobile.Observe(clearRoute with { RelayFallback = true });
Check(mobile.FramesPerSecond == 30 && mobile.BitrateMbps == 3, "cut the rate immediately on relay failover");
mobile.Observe(clearRoute);
Check(mobile.FramesPerSecond == 60 && mobile.BitrateMbps == 3, "restore 60 fps immediately on UDP recovery");
var recovery = new VideoAdaptation(VideoProfile.Choices[4], internet: true);
recovery.EncoderStarted(3, true);
var directRoute = clearRoute with { DirectMedia = true, PendingFrames = 3 };
// 1080p scrolling consumed about 1.6 Mb/s at a nominal 3 Mb/s.
var lean = new VideoAdaptation(VideoProfile.Choices[4], internet: true);
lean.EncoderStarted(3, true);
var scroll = directRoute with { PictureBytes = 3188, WireBytes = 3340, SendInterval = TimeSpan.FromSeconds(1.0 / 60) };
Check(!Session.DeliveryBudgetFull(true, 45, 3, 80, 25_000) &&
    Session.DeliveryBudgetFull(true, 45, 3, 80, 60_000) &&
    Session.DeliveryBudgetFull(true, 45, 3, 160, 10_000), "bound direct bytes and age separately");
Check(Session.DeliveryBudgetFull(false, 150, 3, 110, 40_000) &&
    Session.DeliveryBudgetFull(false, 150, 3, 200, 5_000), "bound relay backlog even on slow routes");
var hevcTrial = new VideoAdaptation(VideoProfile.Choices[4], internet: true);
var hevcMotion = scroll with { Codec = FrameCodec.Hevc420 };
var swipeProfile = VideoProfile.AndroidChoices.Single(p => p.Height == 2160 && p.FramesPerSecond == 120);
var scroll120 = new VideoAdaptation(swipeProfile, internet: true);
var steadySwipe = hevcMotion with { PictureBytes = 5000, WireBytes = 5400,
    SendInterval = TimeSpan.FromMilliseconds(30), Scrolling = true };
for (uint i = 1; i <= 180; ++i)
    scroll120.Observe(steadySwipe with { ReceiptNumber = i <= 60 ? 1 : i, Scrolling = i <= 120,
        WireBytes = i is > 60 and <= 120 ? 8500 : 5400 });
Check(scroll120.BitrateMbps == 3, "stale ACKs, repair overhead and sparse desktop changes cannot earn scroll probes");
for (uint i = 181; i <= 420; ++i) scroll120.Observe(steadySwipe with { ReceiptNumber = i });
Check(scroll120.BitrateMbps == 5 && scroll120.FramesPerSecond == 120, "clean 33 fps 4K scrolling restores quality at a 120 fps cap");
{
    var cellular = new VideoAdaptation(swipeProfile, internet: true);
    var feed = steadySwipe with { SendInterval = TimeSpan.FromMilliseconds(33), PendingFrames = 2,
        PictureBytes = 3000, WireBytes = 3350, LatestReceiptTime = TimeSpan.FromMilliseconds(46) };
    for (uint i = 1; i <= 120; ++i)
        cellular.Observe(feed with { ReceiptNumber = i <= 60 ? 1 : i, WireBytes = i <= 60 ? 3350 : 4700 });
    Check(cellular.BitrateMbps == 3, "neither stale feedback nor excess repairs qualify a slow source for more bitrate");
    for (uint i = 121; i <= 360; ++i)
    {
        int bytes = (int)(cellular.BitrateMbps * 1000);
        cellular.Observe(feed with { ReceiptNumber = i, PictureBytes = bytes, WireBytes = bytes + bytes / 9 });
    }
    Check(cellular.BitrateMbps == 8 && cellular.FramesPerSecond == 120,
        "a 30 Hz source filling 120 fps picture budgets earns measured cellular quality increases");

    var slowDesktop = new VideoAdaptation(swipeProfile, internet: true);
    var phone = feed with { WindowsSurfaces = 1 };
    for (uint i = 1; i <= 24; i++)
    {
        int bytes = (int)(slowDesktop.EncoderMbps(false) * 1_000_000 / (120 * 8));
        slowDesktop.Observe(phone with { ReceiptNumber = i, PictureBytes = bytes, WireBytes = bytes + bytes / 9,
            Scrolling = i % 4 != 0 });
    }
    Check(slowDesktop.BitrateMbps == 4 && slowDesktop.EncoderMbps(false) == 12 && slowDesktop.FramesPerSecond == 120,
        "spend more of the 4 Mbps budget on a real 30 Hz WGC source without raising the wire target or lowering the cap");
    for (uint i = 25; i <= 27; i++)
    {
        Check(slowDesktop.EncoderMbps(true) == 24, "refine a stopped swipe within the existing idle refreshes");
        slowDesktop.Observe(phone with { ReceiptNumber = i, WindowsSurfaces = 0, Scrolling = false,
            SendInterval = TimeSpan.FromMilliseconds(183) });
    }
    Check(slowDesktop.EncoderMbps(true) == 4, "idle traffic does not extend the detail budget");
    for (uint i = 28; i <= 48; i++) slowDesktop.Observe(phone with { ReceiptNumber = i });
    Check(slowDesktop.EncoderMbps(false) > slowDesktop.BitrateMbps, "recover the slow source allowance after idle");
    for (uint i = 49; i <= 50; i++)
        slowDesktop.Observe(phone with { ReceiptNumber = i, SendInterval = TimeSpan.FromMilliseconds(8) });
    Check(slowDesktop.EncoderMbps(false) == slowDesktop.BitrateMbps, "release extra bytes promptly when the desktop wakes");
    slowDesktop.Observe(phone with { ReceiptNumber = 51, WaitedForRoom = true });
    Check(slowDesktop.EncoderMbps(true) == slowDesktop.BitrateMbps, "a blocked sender cancels refinement");

    var handoff = new VideoAdaptation(swipeProfile, internet: true);
    handoff.Observe(phone);
    for (uint i = 1; i <= 17; i++)
        handoff.Observe(phone with { ReceiptNumber = i, RelayFallback = true, DirectMedia = false });
    for (uint i = 0; i <= 420; i++)
    {
        int bytes = (int)(handoff.EncoderMbps(false) * 1000);
        handoff.Observe(phone with { ReceiptNumber = i + 18, SendInterval = TimeSpan.FromMilliseconds(31.25),
            PictureBytes = bytes, WireBytes = bytes + bytes / 10,
            LatestReceiptTime = TimeSpan.FromMilliseconds(i % 12 == 5 ? 72 : 42) });
        if (i == 95) Check(handoff.EncoderMbps(false) == 3, "hold the relay budget for three seconds");
        if (i == 125) Check(handoff.EncoderMbps(false) >= 9, "restore detail at 32 Hz despite isolated late ACKs");
    }
    Check(handoff.BitrateMbps == 12 && handoff.EncoderMbps(false) == 36,
        "measured, drained 4K swipes can reach 12 Mbps with the desktop asleep");

    var fastPhone = new VideoAdaptation(swipeProfile, internet: true);
    for (uint i = 1; i <= 144; i++)
    {
        int bytes = (int)(fastPhone.BitrateMbps * 800);
        fastPhone.Observe(phone with { ReceiptNumber = i, SendInterval = TimeSpan.FromMilliseconds(8.4),
            BaselineReceiptTime = TimeSpan.FromMilliseconds(36), LatestReceiptTime = TimeSpan.FromMilliseconds(42),
            PendingFrames = 5, PictureBytes = bytes, WireBytes = bytes + bytes / 10 });
    }
    Check(fastPhone.BitrateMbps > 5 && fastPhone.EncoderMbps(false) == fastPhone.BitrateMbps,
        "a 120 Hz desktop with five pictures in flight can gain quality without a slow desktop allowance");

    var virtualSwipe = new VideoAdaptation(swipeProfile, internet: true);
    virtualSwipe.EncoderStarted(4.5, true);
    var swipe83 = phone with { WindowsSurfaces = 3, SendInterval = TimeSpan.FromMilliseconds(12),
        PictureBytes = 3800, WireBytes = 4350, PendingFrames = 4 };
    for (uint i = 1; i <= 12; ++i) virtualSwipe.Observe(swipe83 with { ReceiptNumber = i });
    Check(virtualSwipe.BitrateMbps == 4.5 && virtualSwipe.EncoderMbps(false) == 5.625 &&
        virtualSwipe.EncoderMbps(true) == 13.5, "use spare wire capacity on an 83 fps virtual swipe and its first idle refresh");
    virtualSwipe.Observe(swipe83 with { ReceiptNumber = 13, SendInterval = TimeSpan.FromMilliseconds(183) });
    Check(virtualSwipe.EncoderMbps(true) == 4.5, "repeat surfaces cannot extend the sharper idle refresh");
    for (uint i = 14; i <= 36; ++i) virtualSwipe.Observe(swipe83 with { ReceiptNumber = i });
    Check(virtualSwipe.EncoderMbps(false) > virtualSwipe.BitrateMbps, "a fresh swipe can regain detail");
    virtualSwipe.Observe(swipe83 with { ReceiptNumber = 37, PendingFrames = 9 });
    Check(virtualSwipe.EncoderMbps(true) == virtualSwipe.BitrateMbps, "withdraw the extra allowance on queue growth");

    var crowded4K = new VideoAdaptation(swipeProfile, internet: true);
    var latePhone = phone with { WindowsSurfaces = 2, PendingFrames = 14,
        BaselineReceiptTime = TimeSpan.FromMilliseconds(36), LatestReceiptTime = TimeSpan.FromMilliseconds(145),
        OldestPendingAge = TimeSpan.FromMilliseconds(124) };
    uint ack = 500;
    for (int i = 0; i < 24; i++)
    {
        crowded4K.Observe(latePhone with { ReceiptNumber = ++ack,
            SendInterval = TimeSpan.FromSeconds(1.0 / crowded4K.FramesPerSecond) });
        if (i == 11) Check(crowded4K.FramesPerSecond == 60 && crowded4K.EncoderMbps(false) == 4.5,
            "sustained late receipts reduce 4K cadence even when writes never block");
    }
    Check(crowded4K.FramesPerSecond == 30 && !crowded4K.ReducedResolution &&
        crowded4K.BitrateMbps == 3 && crowded4K.EncoderMbps(false) == 9,
        "spend the existing wire budget on clearer pictures before reducing resolution");
    for (int i = 0; i < 36; i++)
        crowded4K.Observe(phone with { ReceiptNumber = ++ack, DirectMedia = false, RelayFallback = true });
    for (int i = 0; i < 36; i++)
        crowded4K.Observe(phone with { ReceiptNumber = ++ack, Scrolling = false, WindowsSurfaces = 0,
            SendInterval = TimeSpan.FromMilliseconds(183) });
    Check(crowded4K.FramesPerSecond == 30, "a relay detour and idle pictures do not release the temporary limit");
    for (int i = 0; i < 420 && crowded4K.FramesPerSecond < 120; i++)
    {
        int bytes = (int)(crowded4K.EncoderMbps(false) * 900);
        crowded4K.Observe(phone with { ReceiptNumber = ++ack, WindowsSurfaces = 2,
            SendInterval = TimeSpan.FromSeconds(1.0 / crowded4K.FramesPerSecond),
            PictureBytes = bytes, WireBytes = bytes + bytes / 10 });
        if (i == 287) Check(crowded4K.FramesPerSecond == 60 && crowded4K.BitrateMbps >= 5,
            "hold the 60 fps cap while rebuilding cellular picture quality");
    }
    Check(crowded4K.FramesPerSecond == 120 && crowded4K.BitrateMbps >= 6 &&
        crowded4K.EncoderMbps(false) == crowded4K.BitrateMbps, "restore quality before returning to 120 fps");
}
var recoveringSwipe = new VideoAdaptation(swipeProfile, internet: true);
recoveringSwipe.EncoderStarted(1.75, true);
var lightSwipe = steadySwipe with { PictureBytes = 1450, WireBytes = 1580, SendInterval = TimeSpan.FromMilliseconds(13) };
{
    var wifiSwipe = lightSwipe with { WriteTime = TimeSpan.FromMilliseconds(7), PacingTime = TimeSpan.FromMilliseconds(6),
        PendingFrames = 1, ReceiptTime = TimeSpan.FromMilliseconds(7), LatestReceiptTime = TimeSpan.FromMilliseconds(7),
        BaselineReceiptTime = TimeSpan.FromMilliseconds(5) };
    var localAuto = new VideoAdaptation(swipeProfile);
    for (uint i = 1; i <= 48; i++) localAuto.Observe(wifiSwipe with { ReceiptNumber = i });
    Check(localAuto.BitrateMbps == 36, "paid UDP spacing does not collapse LAN quality");
    for (uint i = 49; i <= 60; i++) localAuto.Observe(wifiSwipe with { ReceiptNumber = i, WriteTime = TimeSpan.FromMilliseconds(16) });
    Check(localAuto.BitrateMbps == 27, "actual LAN writer stalls still reduce quality");
    for (uint i = 61; i <= 84; i++) localAuto.Observe(wifiSwipe with { ReceiptNumber = i });
    Check(localAuto.BitrateMbps == 30, "restore local bitrate after two healthy windows");
    var weakWifi = new VideoAdaptation(swipeProfile);
    var queuing = wifiSwipe with { PendingFrames = 3, OldestPendingAge = TimeSpan.FromMilliseconds(24) };
    for (uint i = 1; i <= 3; ++i) weakWifi.Observe(queuing with { ReceiptNumber = i });
    Check(weakWifi.BitrateMbps == 28 && weakWifi.FramesPerSecond == 120, "react to queued Wi-Fi frames before an ACK freeze");
    for (uint i = 4; i < 52; ++i)
        weakWifi.Observe(wifiSwipe with { ReceiptNumber = i, Scrolling = false, SendInterval = TimeSpan.FromMilliseconds(183) });
    Check(weakWifi.BitrateMbps == 28, "idle refreshes cannot rebuild the Wi-Fi budget");
    for (uint i = 52; i < 100; ++i) weakWifi.Observe(wifiSwipe with { ReceiptNumber = i });
    Check(weakWifi.BitrateMbps == 29, "probe cautiously after a Wi-Fi queue");
    for (uint i = 100; i < 340; ++i) weakWifi.Observe(wifiSwipe with { ReceiptNumber = i });
    Check(weakWifi.BitrateMbps == 36, "sustained clean delivery restores full local quality");
    var wifiInternet = new VideoAdaptation(swipeProfile, internet: true);
    for (uint i = 1; i <= 96; i++) wifiInternet.Observe(wifiSwipe with { ReceiptNumber = 1 });
    Check(wifiInternet.BitrateMbps == 3, "one fast receipt cannot establish home Wi-Fi capacity");
    for (uint i = 2; i <= 97; i++) wifiInternet.Observe(wifiSwipe with { ReceiptNumber = i });
    Check(wifiInternet.BitrateMbps == 7, "low-delay Internet datagrams can climb past 5 Mbps during 4K swipes");
}
for (uint i = 1; i <= 24; ++i) recoveringSwipe.Observe(lightSwipe with { ReceiptNumber = i });
Check(recoveringSwipe.BitrateMbps == 2, "fresh 4K swipe receipts can restore the emergency rate in two windows");
for (uint i = 25; i <= 108; ++i) recoveringSwipe.Observe(lightSwipe with { ReceiptNumber = i });
Check(recoveringSwipe.BitrateMbps == 3.5, "sustained low-cost 4K swipes recover past startup without extra repair traffic");
var settlingHevc = new VideoAdaptation(VideoProfile.Choices[4], internet: true) { DeferHevcProbesDuringBackoff = true };
settlingHevc.EncoderStarted(3.25, true);
for (uint i = 1; i <= 60; ++i)
    settlingHevc.Observe(hevcMotion with { ReceiptNumber = 1000 + i, PendingFrames = i <= 2 ? 6 : 3,
        LatestReceiptTime = TimeSpan.FromMilliseconds(i <= 2 ? 85 : 45) });
Check(settlingHevc.BitrateMbps == 2.75 && settlingHevc.FramesPerSecond == 60 && !settlingHevc.ReducedResolution,
    "hold full-size HEVC after a cut while fast backoff is active");
for (uint i = 61; i <= 108; ++i) settlingHevc.Observe(hevcMotion with { ReceiptNumber = 1000 + i });
Check(settlingHevc.BitrateMbps == 3.25, "resume HEVC probing on a drained link after backoff");
Console.WriteLine("PASS post-cut HEVC hold and recovery at 60 fps");
// Same 60 Hz motion and isolated stall. Only paired evidence may
// distinguish an old, draining burst from growing delay on one path.
foreach (bool shared in new[] { false, true })
{
    var sample = new VideoAdaptation(VideoProfile.Choices[4], internet: true);
    sample.EncoderStarted(2.5, true);
    for (uint i = 1; i <= 3; ++i)
        sample.Observe(hevcMotion with {
            ReceiptNumber = 200 + i, PendingFrames = 6, SharedPause = shared && i == 1,
            LatestReceiptTime = TimeSpan.FromMilliseconds(200 - i * 35)
        });
    Check(sample.BitrateMbps == (shared ? 2.5 : 2.25), "only discount a measured dual-path pause");
    Console.WriteLine($"PASS descending ACK burst, paired silence={shared}, target={sample.BitrateMbps} Mbps");
    for (uint i = 4; i <= 12; ++i)
        sample.Observe(hevcMotion with { ReceiptNumber = 200 + i, PendingFrames = 6,
            LatestReceiptTime = TimeSpan.FromMilliseconds(110) });
    Check(sample.BitrateMbps <= 2.25 && sample.FramesPerSecond == 60, "continuing pressure still trims quality");
}
var latePulse = new VideoAdaptation(VideoProfile.Choices[4], internet: true);
latePulse.EncoderStarted(8, true);
latePulse.Observe(hevcMotion with { ReceiptNumber = 201, PendingFrames = 7, WaitedForRoom = true,
    SendInterval = TimeSpan.FromMilliseconds(165), LatestReceiptTime = TimeSpan.FromMilliseconds(175) });
latePulse.Observe(hevcMotion with { ReceiptNumber = 202, PendingFrames = 6, SharedPause = true,
    LatestReceiptTime = TimeSpan.FromMilliseconds(135) });
Check(latePulse.BitrateMbps == 8, "late confirmation of a shared outage protects a draining queue");
for (uint i = 203; i <= 204; ++i)
    latePulse.Observe(hevcMotion with { ReceiptNumber = i, PendingFrames = 7,
        LatestReceiptTime = TimeSpan.FromMilliseconds(155) });
Check(latePulse.BitrateMbps < 8, "renewed delay ends shared outage protection");
var rising = new VideoAdaptation(VideoProfile.Choices[4], internet: true);
rising.EncoderStarted(1.75, true);
for (uint i = 1; i <= 48; ++i)
{
    bool queued = i is 37 or 38;
    rising.Observe(hevcMotion with { ReceiptNumber = i, PendingFrames = queued ? 5 : 3,
        LatestReceiptTime = queued ? TimeSpan.FromMilliseconds(73) : hevcMotion.ReceiptTime });
}
Check(rising.BitrateMbps == 1.75 && rising.FramesPerSecond == 60, "hold HEVC bitrate when the queue grew mid-window");
for (uint i = 49; i <= 96; ++i) rising.Observe(hevcMotion with { ReceiptNumber = i });
Check(rising.BitrateMbps == 2, "resume HEVC quality probes after steady feedback");
var early = new VideoAdaptation(VideoProfile.Choices[4], internet: true);
early.EncoderStarted(2.5, true);
var delayedMotion = hevcMotion with { PendingFrames = 6, ReceiptNumber = 10, LatestReceiptTime = TimeSpan.FromMilliseconds(75) };
for (int i = 0; i < 4; ++i) early.Observe(delayedMotion);
Check(early.BitrateMbps == 2.5, "one delayed receipt cannot trim HEVC quality");
early.Observe(delayedMotion with { ReceiptNumber = 11 });
early.Observe(delayedMotion with { ReceiptNumber = 12 });
Check(early.BitrateMbps == 2.25 && early.FramesPerSecond == 60, "trim HEVC once before the send window fills");
var constrained = new VideoAdaptation(VideoProfile.Choices[4], internet: true);
constrained.EncoderStarted(1.5, true);
var overdue = delayedMotion with { OldestPendingAge = TimeSpan.FromMilliseconds(90) };
var hevcOpening = new VideoAdaptation(VideoProfile.Choices[4], internet: true);
hevcOpening.Observe(overdue);
hevcOpening.Observe(overdue with { ReceiptNumber = 11 });
Check(hevcOpening.BitrateMbps == 2.25 && hevcOpening.FramesPerSecond == 60 && !hevcOpening.ReducedResolution,
    "an overdue opening HEVC queue backs off faster without losing cadence or resolution");
var openingBacklog = overdue with { PendingFrames = 8, OldestPendingAge = TimeSpan.FromMilliseconds(125),
    LatestReceiptTime = TimeSpan.FromMilliseconds(130), ReceiptNumber = 12 };
for (int i = 0; i < 4; ++i) hevcOpening.Observe(openingBacklog);
Check(hevcOpening.BitrateMbps == 2.25, "a repeated startup ACK cannot bypass the first cut's cooldown");
hevcOpening.Observe(openingBacklog with { ReceiptNumber = 13 });
Check(hevcOpening.BitrateMbps == 1.5 && hevcOpening.FramesPerSecond == 60 && !hevcOpening.ReducedResolution,
    "continued startup queue growth buys back send capacity before dropping cadence or size");
var viaRelay = hevcMotion with { DirectMedia = false, RelayFallback = true };
hevcOpening.EncoderStarted(1.5, true);
for (uint i = 370; i < 400; i++) hevcOpening.Observe(viaRelay with { ReceiptNumber = i });
hevcOpening.Observe(hevcMotion with { ReceiptNumber = 400 });
Check(hevcOpening.BitrateMbps == 1.25, "do not immediately restore the rate that forced the early detour");
var lateHandoff = new VideoAdaptation(VideoProfile.Choices[4], internet: true);
lateHandoff.EncoderStarted(6, true);
lateHandoff.Observe(hevcMotion with { ReceiptNumber = 4287 });
for (uint i = 4288; i < 4300; ++i) lateHandoff.Observe(viaRelay with { ReceiptNumber = i });
for (uint i = 4300; i <= 4480; ++i) lateHandoff.Observe(hevcMotion with { ReceiptNumber = i });
Check(lateHandoff.BitrateMbps == 3 && lateHandoff.FramesPerSecond == 60,
    "after a late HEVC detour hold the relay target through the settling period");
for (uint i = 4481; i <= 4540; ++i) lateHandoff.Observe(hevcMotion with { ReceiptNumber = i });
Check(lateHandoff.BitrateMbps == 3.5, "new stable direct windows earn a gradual HEVC increase");
for (int i = 0; i < 4; ++i) constrained.Observe(overdue);
constrained.Observe(overdue with { ReceiptNumber = 11 });
Check(constrained.BitrateMbps == 1.5, "a repeated delay sample cannot force a low-rate HEVC cut");
constrained.Observe(overdue with { ReceiptNumber = 12 });
Check(constrained.BitrateMbps == 1.25 && constrained.FramesPerSecond == 60 && !constrained.ReducedResolution,
    "three delayed receipts with overdue pictures trim the rate before the window fills");
constrained.Observe(hevcMotion with { DirectMedia = false, RelayFallback = true });
Check(constrained.BitrateMbps == 1 && constrained.FramesPerSecond == 60, "reserve capacity for a low-rate relay handoff");
constrained.Observe(hevcMotion);
Check(constrained.BitrateMbps == 1.25, "a short relay handoff restores only the prior direct target");
var hevcSize = new VideoAdaptation(VideoProfile.Choices[4], internet: true);
hevcSize.EncoderStarted(2, true);
for (uint i = 1; i <= 48; ++i) hevcSize.Observe(hevcMotion with { ReceiptNumber = i, WaitedForRoom = i % 3 == 0 });
Check(!hevcSize.ReducedResolution && hevcSize.BitrateMbps == 1.5, "try cheaper full-size HEVC first");
for (uint i = 49; i <= 72; ++i) hevcSize.Observe(hevcMotion with { ReceiptNumber = i, WaitedForRoom = i % 3 == 0 });
Check(!hevcSize.ReducedResolution && hevcSize.BitrateMbps == 1.25, "test full-size HEVC below the outage floor");
for (uint i = 73; i <= 96; ++i) hevcSize.Observe(hevcMotion with { ReceiptNumber = i, WaitedForRoom = i % 3 == 0 });
Check(hevcSize.ReducedResolution && hevcSize.BitrateMbps == 1, "resize on sustained HEVC pressure");
for (uint i = 97; i <= 288; ++i) hevcSize.Observe(hevcMotion with { ReceiptNumber = i });
Check(hevcSize.ReducedResolution && hevcSize.BitrateMbps == 2, "verify delivery at 2 Mb/s before restoring the full size");
for (uint i = 289; i <= 336; ++i) hevcSize.Observe(hevcMotion with { ReceiptNumber = i });
Check(!hevcSize.ReducedResolution && hevcSize.BitrateMbps == 2, "restore full HEVC size without a simultaneous bitrate increase");
Console.WriteLine("PASS early HEVC rate cuts and full-size recovery");
Check(hevcTrial.BitrateMbps == 3, "start below the normal Internet target");
for (uint i = 1; i <= 60; ++i) hevcTrial.Observe(hevcMotion with { ReceiptNumber = i });
Check(hevcTrial.BitrateMbps == 3.5, "use a half step while HEVC is starting");
for (uint i = 61; i <= 120; ++i) hevcTrial.Observe(hevcMotion with { ReceiptNumber = i });
Check(hevcTrial.BitrateMbps == 4, "clear HEVC motion earns a gradual increase");
{
    static double SpanMs(DirectVideo.PacketPacer pacer, int packets)
    {
        var elapsed = TimeSpan.Zero;
        for (int i = 1; i < packets; ++i) elapsed += pacer.NextDelay(elapsed);
        return elapsed.TotalMilliseconds;
    }
    double openingMs = SpanMs(new(35, 60, opening: true, wireBytes: 41_800, targetMbps: 3,
        independent: true, warmingUp: true), 35);
    Check(openingMs is > 33 and < 34, "spread the first HEVC picture across two periods");
    Check(SpanMs(new(20, 120, wireBytes: 23_000, targetMbps: 6, steadyHevc: true, slowSource: true), 20) is > 12 and < 13,
        "leave capture time after a funded 30 Hz picture on a clear cellular route");
    Check(SpanMs(new(23, 60, wireBytes: 27_000, targetMbps: 3.25, independent: true, stallKey: true), 23)
            is > 44 and < 45 &&
        SpanMs(new(23, 60, wireBytes: 27_000, targetMbps: 3.25, independent: true), 23) > 66 &&
        SpanMs(new(30, 60, wireBytes: 35_000, targetMbps: 3.25, independent: true, stallKey: true), 30) > 79,
        "shorten only a small stall key, preserving ordinary and oversized packet trains");
    Check(SpanMs(new(18, 60, wireBytes: 21_200, targetMbps: 6, steadyHevc: true), 18) is > 11 and < 12 &&
        SpanMs(new(18, 60, wireBytes: 21_200, targetMbps: 6), 18) > 17 &&
        SpanMs(new(25, 60, wireBytes: 29_822, targetMbps: 5, steadyHevc: true), 25) is > 19 and < 20,
        "leave encode time on a healthy rate increase while limiting the largest motion bursts");

    // The 1080p60 trace pairs a large refresh with a large predictive picture.
    using var socket = new UdpClient();
    using var sender = new DirectVideo(socket, RandomNumberGenerator.GetBytes(32));
    var clear = hevcMotion with { LatestReceiptTime = hevcMotion.ReceiptTime, ReceiptNumber = 900 };
    int credit = 0;
    for (int i = 0; i < 10; ++i) credit = sender.RefreshCredit(clear, 60, 5, 3).Credit;
    double ordinary = SpanMs(new(29, 60, wireBytes: 34_546, targetMbps: 5, independent: true), 29)
                    + SpanMs(new(24, 60, wireBytes: 28_799, targetMbps: 5), 24);
    double accelerated = SpanMs(new(29, 60, wireBytes: 34_546, targetMbps: 5, independent: true, credit: credit), 29);
    credit = sender.RefreshCredit(clear with { WireBytes = 34_546 }, 60, 5, 3).Credit;
    accelerated += SpanMs(new(24, 60, wireBytes: 28_799, targetMbps: 5, credit: credit), 24);
    Check(accelerated is > 40 and < 41 && sender.RefreshCredit(clear with { WireBytes = 28_799 }, 60, 5, 3) == (0, true),
        "the refresh pair must share and exhaust the saved budget");
    Check(sender.RefreshCredit(clear, 60, 5, 3).Credit > 0 && sender.RefreshCredit(clear, 60, 5, 6) == (0, false),
        "discard HEVC savings when the queue grows");
    double draining = SpanMs(new(19, 60, wireBytes: 22003, targetMbps: 2.5, drainingHevc: true), 19);
    var midWrite = new DirectVideo.PacketPacer(19, 60, wireBytes: 21_779, targetMbps: 2.25);
    TimeSpan train = TimeSpan.Zero;
    for (int i = 1; i < 19; i++)
    {
        var delay = midWrite.NextDelay(train, draining: i == 3);
        Check(delay.TotalMilliseconds > 1.8, "an ACK must not compress overdue packets into a burst");
        train += delay;
    }
    Check(train.TotalMilliseconds is > 36 and < 38, "shorten only the unsent part of HEVC picture 2706");
    double queued = SpanMs(new(19, 60, wireBytes: 22003, targetMbps: 2.5), 19);
    Check(draining is > 33 and < 34 && queued is > 60 and < 61 &&
        SpanMs(new(26, 60, wireBytes: 30_000, targetMbps: 2, drainingHevc: true), 26) is > 47.9 and <= 48,
        "cap HEVC pacing on a draining route subject to the peak rate limit");
    Check(SpanMs(new(5, 60, wireBytes: 5000, targetMbps: 1, drainingHevc: true), 5) is > 16 and < 17 &&
        SpanMs(new(24, 60, wireBytes: 27_067, targetMbps: 1.5, independent: true, drainingHevc: true, credit: 1000), 24)
            is > 33 and < 34 &&
        SpanMs(new(24, 60, wireBytes: 27_067, targetMbps: 1.5, independent: true), 24) > 79,
        "shorten low-rate HEVC pacing only while acknowledgments advance");
    Check(SpanMs(new(17, 60, wireBytes: 19_800, targetMbps: 1.25, independent: true, returningHevc: true), 17)
        is > 49 and <= 50, "bound a small HEVC restart after UDP probes");
    Check(SpanMs(new(23, 60, wireBytes: 26_831, targetMbps: 2.25, drainingHevc: true, recoveredHevc: true), 23)
            is > 31 and < 32 &&
        SpanMs(new(23, 60, wireBytes: 26_900, targetMbps: 5, independent: true, drainingHevc: true, recoveredHevc: true), 23)
            is > 16 and < 17 &&
        SpanMs(new(23, 60, wireBytes: 26_900, targetMbps: 5, independent: true, drainingHevc: true), 23) > 33,
        "shorten the first HEVC picture after the queue drains without speeding up normal keyframes");
    Check(SpanMs(new(19, 45, wireBytes: 21_940, targetMbps: 1, recoveredHevc: true), 19) is > 44 and < 45 &&
        SpanMs(new(19, 45, wireBytes: 21_940, targetMbps: 1, drainingHevc: true), 19) > 79,
        "a temporary 45 fps cap should not add an 80 ms write after a drained HEVC stall");
    Console.WriteLine($"PASS planned HEVC refresh pair at 5 Mb/s {ordinary:F1} ms to {accelerated:F1} ms on a clear route");
}
var backedUp = hevcMotion with { SendInterval = TimeSpan.FromMilliseconds(90), WaitedForRoom = true };
for (int i = 0; i < 72; ++i) hevcTrial.Observe(backedUp);
Check(hevcTrial.BitrateMbps <= 2, "sustained HEVC pressure reduces the rate");
var flap = new VideoAdaptation(VideoProfile.Choices[4], internet: true);
flap.Observe(hevcMotion);
for (int i = 0; i < 4; ++i)
{
    flap.Observe(hevcMotion with { DirectMedia = false, RelayFallback = true });
    flap.Observe(hevcMotion);
    Check(flap.FramesPerSecond == 60 && flap.BitrateMbps == 3, "short relay detours preserve HEVC motion settings");
}
Console.WriteLine("PASS cautious Internet startup and repeated HEVC handoffs");

for (uint i = 1; i <= 48; i++) lean.Observe(scroll with { ReceiptNumber = i, WaitedForRoom = i > 24 });
Check(!lean.ReducedResolution && lean.BitrateMbps == 3, "keep inexpensive full-size motion across a short stall");
for (uint i = 49; i <= 60; i++) lean.Observe(scroll with { ReceiptNumber = i, WaitedForRoom = true });
Check(!lean.ReducedResolution && lean.BitrateMbps == 1.5 && lean.FramesPerSecond == 60,
    "persistent pressure trims bitrate without making the picture smaller and more expensive");
for (uint i = 61; i <= 108; i++) lean.Observe(scroll with { ReceiptNumber = i });
Check(!lean.ReducedResolution && lean.BitrateMbps == 1.75, "recovery never demotes an efficient full-size stream");
var costly = new VideoAdaptation(VideoProfile.Choices[4], internet: true);
costly.EncoderStarted(3, true);
for (uint i = 1; i <= 48; i++) costly.Observe(scroll with { ReceiptNumber = i, WireBytes = 4320, WaitedForRoom = i > 24 });
Check(!costly.ReducedResolution && costly.BitrateMbps == 1.5, "account for recovery traffic at full size first");
for (int i = 0; i < 24; i++) recovery.Observe(directRoute with { WaitedForRoom = true });
Check(recovery.BitrateMbps == 2 && recovery.FramesPerSecond == 60 && !recovery.ReducedResolution,
    "first reduce the bitrate at full size");
for (int i = 0; i < 24; i++) recovery.Observe(directRoute with { WaitedForRoom = i % 3 == 0 });
Check(recovery.BitrateMbps == 1.75 && recovery.FramesPerSecond == 60 && recovery.ReducedResolution,
    "resize only after congestion persists at the lower bitrate");
for (int i = 0; i < 48; i++) recovery.Observe(directRoute with {
    WriteTime = TimeSpan.FromMilliseconds(30), PacingTime = TimeSpan.FromMilliseconds(11) });
Check(recovery.BitrateMbps == 1 && recovery.FramesPerSecond == 60, "blocked time beyond pacing still reduces rate");
for (int i = 0; i < 72; i++) recovery.Observe(directRoute with { WaitedForRoom = true });
Check(recovery.FramesPerSecond == 33, "sustained backpressure limits direct video");
recovery.Observe(clearRoute with { RelayFallback = true });
recovery.Observe(directRoute);
Check(recovery.FramesPerSecond == 33 && recovery.BitrateMbps == 1, "a brief handoff cannot erase congestion");
for (int i = 0; i < 24; i++) recovery.Observe(directRoute with { ReceiptNumber = 72 });
Check(recovery.FramesPerSecond == 33, "one repeated receipt cannot accelerate recovery");
for (uint i = 73; i <= 84; i++) recovery.Observe(directRoute with { ReceiptNumber = i });
Check(recovery.FramesPerSecond == 43, "probe cadence in smaller steps on fresh receipts");
for (uint i = 85; i <= 108; i++) recovery.Observe(directRoute with { ReceiptNumber = i });
Check(recovery.FramesPerSecond == 60 && recovery.BitrateMbps == 1, "a drained UDP route restores cadence before quality");
var pacedRoute = directRoute with { WriteTime = TimeSpan.FromMilliseconds(12),
    PacingTime = TimeSpan.FromMilliseconds(11), PictureBytes = 1500, PendingFrames = 5 };
for (uint i = 109; i <= 300; i++) recovery.Observe(pacedRoute with { ReceiptNumber = i });
Check(recovery.BitrateMbps == 2 && recovery.ReducedResolution, "planned pacing permits recovery without a resolution jump");
for (uint i = 301; i <= 492; i++) recovery.Observe(pacedRoute with { ReceiptNumber = i });
Check(recovery.BitrateMbps == 4 && !recovery.ReducedResolution, "a clear route restores the full-size stream");
Console.WriteLine("PASS mobile congestion, relay fallback and gradual recovery");

var fast = new VideoAdaptation(VideoProfile.Choices[4], internet: true);
fast.EncoderStarted(10, true);
var growing = clearRoute with { DirectMedia = true, PendingFrames = 6, ReceiptNumber = 10,
    LatestReceiptTime = TimeSpan.FromMilliseconds(75) };
for (int i = 0; i < 4; ++i) fast.Observe(growing);
Check(fast.BitrateMbps == 10, "one delayed UDP sample cannot trigger early backoff");
fast.Observe(growing with { ReceiptNumber = 11 });
Check(fast.BitrateMbps == 7 && fast.FramesPerSecond == 60, "two late UDP arrivals with a growing queue protect cadence");
fast.Observe(growing with { ReceiptNumber = 12, PendingFrames = 8, WaitedForRoom = true });
Check(fast.BitrateMbps == 7, "the same burst cannot trigger another immediate bitrate drop");
Console.WriteLine("PASS early UDP congestion response at 60 fps");

var sudden = new VideoAdaptation(VideoProfile.Choices[4], internet: true);
sudden.EncoderStarted(8, true);
var silent = clearRoute with { DirectMedia = true, ReceiptNumber = 835,
    OldestPendingAge = TimeSpan.FromMilliseconds(96), PendingFrames = 6 };
sudden.Observe(silent with { PendingFrames = 1 });
sudden.Observe(silent with { OldestPendingAge = TimeSpan.FromMilliseconds(50) });
Check(sudden.BitrateMbps == 8, "neither a lone late frame nor an on-time queue is a delivery stall");
sudden.Observe(silent);
Check(sudden.BitrateMbps == 6 && sudden.FramesPerSecond == 60, "cut bitrate before the next acknowledgment or a full window");
sudden.Observe(silent with { PendingFrames = 7, OldestPendingAge = TimeSpan.FromMilliseconds(120) });
Check(sudden.BitrateMbps == 6, "one sudden stall cannot cause repeated early cuts");
Console.WriteLine("PASS sudden UDP feedback stall preserves motion");

var hevcRecoveryProbe = new VideoAdaptation(VideoProfile.Choices[4], internet: true);
hevcRecoveryProbe.EncoderStarted(8, true);
hevcRecoveryProbe.Observe(silent with { Codec = FrameCodec.Hevc420 });
var busyHevc = hevcMotion with { PictureBytes = 11_000, WireBytes = 12_000 };
for (uint i = 1; i <= 120; ++i) hevcRecoveryProbe.Observe(busyHevc with { ReceiptNumber = 835 + i });
Check(hevcRecoveryProbe.BitrateMbps == 6 && hevcRecoveryProbe.FramesPerSecond == 60, "hold high-rate HEVC after congestion");
for (uint i = 121; i <= 132; ++i)
    hevcRecoveryProbe.Observe(busyHevc with { ReceiptNumber = 835 + i, PictureBytes = 15_000, WireBytes = 16_000 });
for (uint i = 133; i <= 252; ++i) hevcRecoveryProbe.Observe(busyHevc with { ReceiptNumber = 835 + i });
Check(hevcRecoveryProbe.BitrateMbps == 6, "a large burst breaks the clean window streak");
for (uint i = 253; i <= 372; ++i) hevcRecoveryProbe.Observe(busyHevc with { ReceiptNumber = 835 + i });
Check(hevcRecoveryProbe.BitrateMbps == 6.5, "probe gently after four seconds of steady HEVC delivery");

var brief = new VideoAdaptation(VideoProfile.Choices[4], internet: true);
brief.EncoderStarted(6, true);
brief.Observe(silent);
brief.Observe(clearRoute with { DirectMedia = true, ReceiptNumber = 841 });
Check(brief.BitrateMbps == 6, "a brief silence followed by a drained queue preserves a modest rate");
brief.Observe(silent with { ReceiptNumber = 841 });
brief.Observe(silent with { ReceiptNumber = 841, PendingFrames = 7, OldestPendingAge = TimeSpan.FromMilliseconds(112) });
Check(brief.BitrateMbps == 5, "ongoing pressure still protects the direct route");
brief.Observe(clearRoute with { RelayFallback = true });
Check(brief.BitrateMbps == 3 && brief.FramesPerSecond == 60, "preserve cadence while testing a smaller relay budget");
brief.Observe(clearRoute with { DirectMedia = true, ReceiptNumber = 862 });
Check(brief.BitrateMbps == 5 && brief.FramesPerSecond == 60, "short relay detours restore the previous direct budget");
Console.WriteLine("PASS brief UDP stalls and handoffs preserve motion and quality");

var recurring = new VideoAdaptation(VideoProfile.Choices[4], internet: true);
recurring.EncoderStarted(5, true);
var blackout = silent with { PendingFrames = 10, OldestPendingAge = TimeSpan.FromMilliseconds(180) };
for (int i = 0; i < 4; i++) recurring.Observe(blackout);
Check(recurring.BitrateMbps == 5, "one prolonged outage counts once");
var drained = scroll with { ReceiptNumber = 840 };
recurring.Observe(drained);
recurring.Observe(blackout with { ReceiptNumber = 840 });
Check(recurring.BitrateMbps == 4 && recurring.FramesPerSecond == 60, "a second outage trims bitrate before motion");
for (uint i = 841; i <= 960; i++) recurring.Observe(drained with { ReceiptNumber = i });
Check(recurring.BitrateMbps == 4, "avoid rebounding into another outage");
for (uint i = 961; i <= 1032; i++) recurring.Observe(drained with { ReceiptNumber = i });
Check(recurring.BitrateMbps == 5, "sustained clear delivery restores quality");
var weak = new VideoAdaptation(VideoProfile.Choices[4], internet: true);
var delayedAck = hevcMotion with { WaitedForRoom = true, SendInterval = TimeSpan.FromMilliseconds(300), PendingFrames = 1 };
weak.Observe(delayedAck);
weak.Observe(hevcMotion with { ReceiptNumber = 10 });
weak.Observe(delayedAck with { ReceiptNumber = 11 });
Check(weak.BitrateMbps == 2.5 && weak.FramesPerSecond == 60 && !weak.ReducedResolution,
    "repeated long waits trim even a 3 Mbps target after the queue drains");
for (uint i = 12; i < 324; i++) weak.Observe(hevcMotion with { ReceiptNumber = i });
Check(weak.BitrateMbps == 2.5 && weak.FramesPerSecond == 60, "hold HEVC quality after clustered outages without reducing cadence");
for (uint i = 324; i < 372; i++) weak.Observe(hevcMotion with { ReceiptNumber = i });
Check(weak.BitrateMbps == 2.75, "take a smaller first HEVC quality step after a stall");
for (uint i = 372; i < 420; i++) weak.Observe(hevcMotion with { ReceiptNumber = i });
Check(weak.BitrateMbps == 3.25, "restore the usual HEVC step after sustained clear delivery");
var intermittent = new VideoAdaptation(VideoProfile.Choices[4], internet: true);
intermittent.EncoderStarted(1.75, true);
intermittent.Observe(delayedAck);
intermittent.Observe(hevcMotion with { ReceiptNumber = 10 });
intermittent.Observe(delayedAck with { ReceiptNumber = 11 });
Check(intermittent.BitrateMbps == 1.5 && !intermittent.ReducedResolution,
    "intermittent waits alone preserve the full-size HEVC floor");
Console.WriteLine("PASS recurring UDP stalls reduce bitrate while keeping 60 fps");

foreach (var codec in new[] { FrameCodec.H264, FrameCodec.Hevc420 })
{
    var motion = new VideoAdaptation(VideoProfile.Choices[4]);
    for (int i = 0; i < 36; i++)
        motion.Observe(new VideoDelivery(codec, TimeSpan.FromMilliseconds(1), 3, TimeSpan.FromMilliseconds(90)));
    Check(motion.FramesPerSecond == 60 && motion.BitrateMbps < VideoAdaptation.InitialBitrateMbps,
        "late viewer acknowledgments reduce bitrate before motion cadence");
    Feed(motion, codec, TimeSpan.FromMilliseconds(1), 2, 36);
    motion.UseFrameRateOnly();
    Feed(motion, codec, TimeSpan.FromMilliseconds(20), 12, 12);
    Check(motion.FramesPerSecond == 60, "one bad window on a fixed encoder preserves cadence");
    Feed(motion, codec, TimeSpan.FromMilliseconds(20), 12, 12);
    Check(motion.FramesPerSecond < 60, "sustained sender overload still backs off");
}
Console.WriteLine("PASS 60 fps AVC and HEVC 4:2:0 distinguish slow feedback from sender overload");

{
    using var tls = new SslStream(new MemoryStream());
    var lan = new Session.VideoReceipts(false, null);
    for (int i = 0; i < 8; i++) lan.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
    Check(!await lan.WaitForRoomAsync(tls, 120, 36, null, default), "ordinary LAN viewers need no Android feedback");
    lan.AndroidVideoRequested = true;
    var wait = lan.WaitForRoomAsync(tls, 120, 36, null, default).AsTask();
    Check(!wait.IsCompleted, "a slow 4K120 phone bounds the local capture queue");
    lan.Received(3);
    Check(!await wait, "a cumulative decode receipt reopens local capture without a route change");
    using var retry = new DirectRetry((IPAddress.Loopback, IPAddress.Loopback));
    var saved = new Session.VideoReceipts(false, null) { AndroidVideoRequested = true, Retry = retry };
    saved.EnableParity();
    saved.EnablePathTiming();
    saved.RequestRepair(0);
    // Decoder replacement can discard the first picture before either TCP
    // keyframe has a playback receipt. Their bytes exceed the fallback budget.
    saved.Sending(Stopwatch.GetTimestamp(), FrameCodec.H264);
    saved.RecordSize(89482);
    saved.Sending(Stopwatch.GetTimestamp(), FrameCodec.Hevc420);
    saved.RecordSize(91315);
    Check(!await saved.WaitForRoomAsync(tls, 120, 36, null, default) &&
        !saved.Snapshot(FrameCodec.Hevc420, TimeSpan.Zero).RelayFallback, "local TCP plays while UDP is checked");
    using var path = new DirectVideo(new UdpClient(), RandomNumberGenerator.GetBytes(32));
    saved.Attach(path);
    var blocked = saved.WaitForRoomAsync(tls, 120, 36, null, default).AsTask();
    Check(!blocked.IsCompleted, "unacknowledged startup keyframes fill the TCP byte budget");
    saved.RequestUdp(2);
    Check(await blocked && path.PathTiming &&
        path.ForwardErrorCorrection && saved.RelayRepairEnabled, "a saved Android LAN session can switch to protected UDP");
    Check(saved.Snapshot(FrameCodec.Hevc420, TimeSpan.Zero).PendingFrames == 0,
        "the confirmed TCP prefix must not block picture three on either route");

    var offer = new byte[12];
    IPAddress.Loopback.GetAddressBytes().CopyTo(offer, 0);
    BinaryPrimitives.WriteUInt16BigEndian(offer.AsSpan(4), 49000);
    var rejected = false;
    using var invalid = await DirectReceipts.OpenAsync(tls, true, default, offer, (reply, _) => {
        rejected = reply.Length == 76 && !reply.Span.ContainsAnyExcept((byte)0);
        return ValueTask.CompletedTask;
    }, (IPAddress.Loopback, IPAddress.Parse("127.0.0.2")));
    Check(invalid is null && rejected, "a LAN offer cannot redirect video to a different IP from its TLS peer");

    var policy = new VideoAdaptation(VideoProfile.Choices[4]);
    for (int i = 0; i < 12; i++)
        policy.Observe(new VideoDelivery(FrameCodec.Hevc420, TimeSpan.Zero, 3) { WaitedForRoom = true });
    Check(policy.BitrateMbps < VideoAdaptation.InitialBitrateMbps && policy.FramesPerSecond == 60,
        "backpressure lowers automatic quality even when local TCP writes complete immediately");
    Console.WriteLine("PASS Android local capture waits for decoder progress and adapts to sustained backlog");
}

var outgoing = new ViewerInputQueue();
var move = new ControlInput(17, new RemoteInput(InputKind.Move, 1, 2));
var newest = new ControlInput(17, new RemoteInput(InputKind.Move, 7, 9));
var click = new ControlInput(17, new RemoteInput(InputKind.LeftDown, 7, 9));
var buttonUp = new ControlInput(17, new RemoteInput(InputKind.LeftUp, 1, 2));
var release = new ControlInput(17, new RemoteInput(InputKind.ReleaseAll));
var newestReceipt = new ControlInput(0, RemoteInput.VideoReceipt(12));
Check(outgoing.TryWrite(new ControlInput(0, RemoteInput.VideoReceipt(3))), "first receipt accepted");
Check(outgoing.TryWrite(move) && outgoing.TryWrite(newest) && outgoing.TryWrite(click), "input burst accepted");
Check(outgoing.TryWrite(move) && outgoing.TryWrite(buttonUp) && outgoing.TryWrite(newestReceipt), "subsequent movement accepted");
using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
{
    var observed = new List<ControlInput>();
    await foreach (var item in outgoing.ReadAllAsync(timeout.Token))
    {
        observed.Add(item);
        if (observed.Count == 5) break;
    }
    Check(observed.SequenceEqual(new[] { newest, click, move, buttonUp, newestReceipt }),
        "coalescing preserves click ordering and prioritizes user input over the newest receipt");
}
var crowded = new ViewerInputQueue();
for (int i = 0; i < 128; i++) Check(crowded.TryWrite(click), "discrete input stays queued");
Check(crowded.TryWrite(move) && !crowded.TryWrite(buttonUp), "overflow drops motion and signals a discrete event failure");
Check(crowded.TryWrite(release), "a full control queue can still release held inputs");
Console.WriteLine("PASS viewer coalesces motion and prioritizes ordered input over receipts");

var previewClock = new TestClock();
var freshness = new PreviewFreshness(previewClock);
Check(!freshness.IsFresh, "input is paused until at least one frame is displayed");
freshness.MarkDisplayed();
previewClock.Advance(TimeSpan.FromMilliseconds(749));
Check(freshness.IsFresh, "preview is recent just before expiry");
previewClock.Advance(TimeSpan.FromMilliseconds(1));
Check(!freshness.IsFresh, "preview expires when display stops");
freshness.MarkDisplayed();
Check(freshness.IsFresh, "a fresh display allows input again");

var stalledInput = new ViewerInputQueue();
Check(stalledInput.TryWrite(click) && stalledInput.TryWrite(move)
    && stalledInput.TryWrite(newestReceipt), "queue previously granted input and a receipt");
Check(stalledInput.ReleaseAfterStall(click.Permission), "stalled preview queues a control release");
Check(stalledInput.TryWrite(click) && stalledInput.TryWrite(release), "focus loss cancels a queued drag and replaces the prior release");
using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
{
    var events = new List<ControlInput>();
    await foreach (var item in stalledInput.ReadAllAsync(timeout.Token))
    {
        events.Add(item);
        if (events.Count == 2) break;
    }
    Check(events.SequenceEqual(new[] { release, newestReceipt }), "stale input is replaced with release and receipt survives");
}
Console.WriteLine("PASS stale previews suppress input and clear queued control events");

// GPU presentation and video receipts can both continue while the UI
// cannot process a key-up. Only a live UI may renew control.
var ui = new PreviewFreshness(previewClock);
ui.MarkDisplayed();
var blockedUi = new ViewerInputQueue(ui);
using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
{
    await using var stream = blockedUi.ReadAllAsync(timeout.Token).GetAsyncEnumerator();
    blockedUi.TryWrite(click);
    Check(await stream.MoveNextAsync() && stream.Current == click, "button held before the UI stalls");
    blockedUi.TryWrite(move);
    blockedUi.TryWrite(new ControlInput(0, new RemoteInput(InputKind.LocalCursor, 1)));
    previewClock.Advance(PreviewFreshness.MaximumAge);
    blockedUi.TryWrite(newestReceipt);
    Check(await stream.MoveNextAsync() && stream.Current == release, "sender releases before decoder feedback");
    blockedUi.TryWrite(click);
    Check(await stream.MoveNextAsync() && stream.Current == newestReceipt, "stale movement and cursor preference cleared, feedback preserved");
    ui.MarkDisplayed();
    blockedUi.TryWrite(click);
    Check(await stream.MoveNextAsync() && stream.Current == click, "fresh UI restores input");
}
Console.WriteLine("PASS held controls are released while decoding continues on a blocked UI");

using (var mailbox = new LatestFrame<TestFrame>())
{
    var a = new TestFrame();
    var b = new TestFrame();
    var c = new TestFrame();
    Check(mailbox.Publish(a) && !mailbox.Publish(b), "only one pending presentation is scheduled");
    Check(a.Disposed && !b.Disposed && mailbox.Take() == b, "the stale frame is released and the latest taken");
    b.Dispose();
    Check(mailbox.Publish(c) && !c.Disposed, "future frames can schedule another presentation");
    mailbox.Dispose();
    var late = new TestFrame();
    Check(c.Disposed && !mailbox.Publish(late) && late.Disposed && mailbox.Take() is null,
        "closing releases pending and later frames");
}
Console.WriteLine("PASS latest preview releases stale and closed-session frames");

var local = NetworkInterface.GetAllNetworkInterfaces()
    .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up)
    .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
    .Select(entry => entry.Address).First(LanAddress.IsPrivate);

Check(LanAddress.Parse("192.168.2.30").ToString() == "192.168.2.30", "private address");
Check(!LanAddress.IsPrivate(IPAddress.Parse("8.8.8.8")), "public address excluded");
Check(!LanAddress.IsPrivate(IPAddress.Loopback), "loopback excluded");
Check(!LanAddress.IsPrivate(IPAddress.IPv6Loopback), "IPv6 excluded");
ExpectFormat(() => LanAddress.Parse("192.168.001.20"));
ExpectFormat(() => Pairing.Parse("invalid"));
Console.WriteLine("PASS address and code validation");

var frame = new byte[] { 1, 7, 3, 9 };
var pointer = new FramePointer(12345, ushort.MaxValue);
var pointerReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var receiptObserved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var startupReceipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
Check(FramePointer.ToPixel(FramePointer.Normalize(1599, 1600), 1600) == 1599, "pointer endpoint maps to last pixel");
Check(FramePointer.ToPixel(FramePointer.Normalize(759, 1600), 1600) == 759, "interior pointer round trip");
Check(FramePointer.Normalize(8, 1) == 0 && FramePointer.ToPixel(999, 1) == 0, "one-pixel preview");
using var invitation = new Invitation();
using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
var accepted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var waiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var displayed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
int prompts = 0, captures = 0;
var diagnostics = new ConcurrentQueue<string>();
var receivedInput = new ConcurrentQueue<RemoteInput>();
var inputDelivered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var stalledRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var freshPicture = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
uint resumeFrom = 0;
uint lastVideo = 0;
var permissions = Channel.CreateUnbounded<ulong>();
var afterResize = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
int resize = 0;
var input = Channel.CreateBounded<ControlInput>(32);
int releases = 0;
int jpegRequested = 0;
var jpegDisplayed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var localPointer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var grant = new InputGrant(item => {
    receivedInput.Enqueue(item);
    inputDelivered.TrySetResult(true);
    if (item.Kind == InputKind.LeftDown) resumed.TrySetResult();
    if (item.Kind == InputKind.RightDown) afterResize.TrySetResult();
}, () => {
    Interlocked.Increment(ref releases);
    stalledRelease.TrySetResult();
}, enabled => localPointer.TrySetResult(enabled));
var listener = new TcpListener(local, Session.Port);
var sparseObserved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var hevcDisplayed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var returnedToH264 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
var confirmed = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
var lateDetail = new TaskCompletionSource<ReadOnlyMemory<byte>>(TaskCreationOptions.RunContinuationsAsynchronously);
uint interruptedFrame = 0;
int offerDisplay = 0;
uint offeredFrame = 0;
int peerHevc = 0;
bool largeFramesOffered = false;
var mixedText = new byte[] { 17, 23, 42 };
var largePicture = new byte[24_654];
new Random(42).NextBytes(largePicture);
bool mixedOffered = false;
bool scrollOffered = false;
var announced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
listener.Start();
try
{
    var server = Session.ShareAsync(listener, local, invitation, (peer, token) =>
    {
        Interlocked.Increment(ref prompts);
        Check(peer.Equals(local), "peer address");
        waiting.TrySetResult(true);
        return accepted.Task.WaitAsync(token);
    }, () =>
    {
        Interlocked.Increment(ref captures);
        if (Interlocked.Exchange(ref resize, 0) != 0) grant.DisplayChanged();
        var codec = Volatile.Read(ref peerHevc) == 1 ? FrameCodec.Hevc444 : FrameCodec.H264;
        if (scrollOffered && codec == FrameCodec.Hevc444 && captures == 2)
            return new VideoFrame(codec, largePicture, pointer) { Scroll = true };
        return Volatile.Read(ref jpegRequested) == 0
            ? new VideoFrame(codec, codec == FrameCodec.Hevc444 ? largePicture : frame, pointer)
              { MixedText = codec == FrameCodec.Hevc444 && mixedOffered ? mixedText : default }
            : new VideoFrame(FrameCodec.Jpeg, frame);
    }, stop.Token, diagnostics.Enqueue, grant, framesPerSecond: 60,
        requestJpeg: () => Interlocked.Increment(ref jpegRequested),
        videoDelivery: delivery => {
            if (delivery.AcceptsSparseVideo) sparseObserved.TrySetResult(true);
            mixedOffered = delivery.AcceptsMixedText && delivery.AcceptsLargeMixedText;
            scrollOffered = delivery.AcceptsScroll;
            if (delivery.PendingFrames.HasValue)
                startupReceipt.TrySetResult(delivery.ReceiptTime is null);
            if (delivery.PendingFrames.HasValue && delivery.ReceiptTime is { } elapsed && elapsed >= TimeSpan.Zero)
                receiptObserved.TrySetResult(true);
        }, waitForFrame: async (delay, token) => {
            // Hold the first capture until the viewer's announcement arrives.
            await announced.Task.WaitAsync(token);
            await Task.Delay(delay, token);
        }, allowLargeHevc444: () => largeFramesOffered = true, setHevc444: enabled => {
            if (enabled) Check(largeFramesOffered, "large frame support arrives before HEVC activation");
            Volatile.Write(ref peerHevc, enabled ? 1 : 0);
            announced.TrySetResult();
        }, confirmUnchanged: () => Volatile.Read(ref peerHevc) == 1 &&
            Volatile.Read(ref lastVideo) != Volatile.Read(ref interruptedFrame),
        stillText: () => lateDetail.Task.IsCompleted
            ? Task.FromResult<ReadOnlyMemory<byte>>(new byte[]{ 5, 7, 11 }) : lateDetail.Task);

    using (var otherInvitation = new Invitation())
    using (var wrongPin = Pairing.Parse(otherInvitation.Code))
        await ExpectRejectedAsync(wrongPin, typeof(AuthenticationException), expectedStage: ViewStage.Securing);

    // Keep the fingerprint and alter the one-time token without touching the network protocol.
    var code = invitation.Code;
    using (var wrongToken = Pairing.Parse(string.Concat(code[0] == 'A' ? "B" : "A", code[1..])))
        await ExpectRejectedAsync(wrongToken, typeof(IOException), expectedStage: ViewStage.Pairing);

    Check(diagnostics.Any(message => message.StartsWith("TLS negotiation") || message.Contains("disconnected during pairing")),
        "host reports that the peer stopped before sending a pairing request");
    Check(diagnostics.Any(message => message.StartsWith("Pairing rejected")), "host reports rejected token");
    Check(Volatile.Read(ref prompts) == 0, "bad credentials never request approval");
    Check(Volatile.Read(ref captures) == 0, "bad credentials cannot capture");
    Console.WriteLine("PASS wrong certificate and wrong pairing secret rejected");

    using var legitimate = Pairing.Parse(invitation.Code);
    using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
    var viewer = Session.ViewAsync(local, legitimate, () => { }, memory => {
        Check(memory.Revision == Volatile.Read(ref lastVideo) + 1, "queued picture matches its subsequent receipt across codec changes");
        Check(memory.Data.Span.SequenceEqual(memory.Codec == FrameCodec.Hevc444 ? largePicture : frame),
            "complete frame contents across TLS writes and codec changes");
        Check(memory.Scroll == (memory.Revision == 2), "only the negotiated second picture uses scroll reconstruction");
        if (memory.Codec == FrameCodec.Hevc444 && hevcDisplayed.Task.IsCompleted && !memory.Scroll)
            Check(memory.MixedText.Span.SequenceEqual(mixedText), "mixed update belongs to the advertised HEVC picture");
        else
            Check(memory.MixedText.IsEmpty, "no update before negotiation or on codec fallback");
        if (memory.Codec is FrameCodec.H264 or FrameCodec.Hevc444)
        {
            if (memory.Codec == FrameCodec.Hevc444) hevcDisplayed.TrySetResult(true);
            else if (hevcDisplayed.Task.IsCompleted) returnedToH264.TrySetResult(true);
            displayed.TrySetResult(true);
            if (memory.Pointer.HasValue)
            {
                Check(memory.Pointer == pointer, "cursor position is preserved");
                pointerReceived.TrySetResult(true);
            }
        }
        if (memory.Codec == FrameCodec.Jpeg)
        {
            Check(memory.Pointer is null, "hidden cursor clears viewer overlay");
            jpegDisplayed.TrySetResult(true);
        }
        return ValueTask.CompletedTask;
    }, disconnect.Token, input: input.Reader.ReadAllAsync(disconnect.Token), permissionsChanged: permission => {
        permissions.Writer.TryWrite(permission);
    }, videoReceived: count => {
        Volatile.Write(ref lastVideo, count);
        // A newer frame must arrive before the old refinement finishes.
        if (Volatile.Read(ref interruptedFrame) != 0 && !lateDetail.Task.IsCompleted)
            lateDetail.SetResult(new byte[] { 99 });
        var threshold = Volatile.Read(ref resumeFrom);
        if (threshold != 0)
        {
            if (count >= threshold) freshPicture.TrySetResult(count);
            return;
        }
        if (count == 1 || (count % 3 == 0 && startupReceipt.Task.IsCompleted))
            input.Writer.TryWrite(new ControlInput(0, RemoteInput.VideoReceipt(count)));
        if (Volatile.Read(ref offerDisplay) != 0 && count % 3 != 0)
        {
            Volatile.Write(ref offeredFrame, count);
            input.Writer.TryWrite(new ControlInput(0, RemoteInput.Displayed(count, refine: true)));
        }
    }, supportsHevc444: true, supportsLargeHevc444: true, supportsMixedText: true, supportsLargeMixedText: true, supportsScroll: true,
    unchanged: (count, detail) => {
        if (detail.IsEmpty && !confirmed.Task.IsCompleted)
        {
            if (!lateDetail.Task.IsCompleted) Volatile.Write(ref interruptedFrame, count);
            return;
        }
        if (!confirmed.Task.IsCompleted)
            Check(detail.Span.SequenceEqual(new byte[]{ 5, 7, 11 }), "refinement accompanies the confirmed picture");
        else
            Check(detail.IsEmpty, "a held picture receives at most one text refinement");
        confirmed.TrySetResult(count);
    });

    await waiting.Task.WaitAsync(stop.Token);
    await Task.Delay(250, stop.Token);
    Check(!displayed.Task.IsCompleted && Volatile.Read(ref captures) == 0, "no frames before host approval");
    accepted.SetResult(true);
    await displayed.Task.WaitAsync(stop.Token);
    Check(hevcDisplayed.Task.IsCompleted, "early HEVC announcement applies to the first frame");
    await pointerReceived.Task.WaitAsync(stop.Token);
    Check(await startupReceipt.Task.WaitAsync(stop.Token), "decoder startup is excluded from steady delivery time");
    await receiptObserved.Task.WaitAsync(stop.Token);
    Check(!sparseObserved.Task.IsCompleted, "regular video cadence until the viewer opts in");
    await input.Writer.WriteAsync(new ControlInput(0, new RemoteInput(InputKind.SparseVideo)), stop.Token);
    await sparseObserved.Task.WaitAsync(stop.Token);
    await hevcDisplayed.Task.WaitAsync(stop.Token);
    Check(!confirmed.Task.IsCompleted, "delivery alone does not confirm presentation");
    Volatile.Write(ref offerDisplay, 1);
    var revision = await confirmed.Task.WaitAsync(stop.Token);
    Volatile.Write(ref offerDisplay, 0);
    Check(interruptedFrame != 0 && revision > interruptedFrame, "motion supersedes pending text without sending a stale patch");
    Check(revision != 0 && revision == Volatile.Read(ref offeredFrame), "only the displayed revision can be confirmed");
    Check(revision % 3 != 0, "a presentation between regular receipts can be refined");
    Console.WriteLine("PASS idle confirmation requires the displayed picture and resumes video on change");
    await input.Writer.WriteAsync(new ControlInput(0, new RemoteInput(InputKind.RequestH264)), stop.Token);
    await returnedToH264.Task.WaitAsync(stop.Token);
    Check(grant.Permission == 0, "view-only cursor does not grant control");
    Console.WriteLine("PASS consent gates frames and view-only clients receive the pointer and acknowledge delivery");

    var cursor = new ControlInput(0, new RemoteInput(InputKind.LocalCursor, 1));
    await input.Writer.WriteAsync(cursor, stop.Token);
    await input.Writer.WriteAsync(new ControlInput(0, new RemoteInput(InputKind.RequestJpeg)), stop.Token);
    await jpegDisplayed.Task.WaitAsync(stop.Token);
    Check(!localPointer.Task.IsCompleted, "view-only feedback cannot hide the host pointer");
    Check(Volatile.Read(ref jpegRequested) == 1 && grant.Permission == 0, "viewer JPEG fallback works without control permission");
    Console.WriteLine("PASS H.264 frame markers and in-session JPEG fallback");

    var key = new RemoteInput(InputKind.KeyDown, 0x41);
    Check(grant.Permission == 0 && !permissions.Reader.TryPeek(out _), "session starts view-only");
    await input.Writer.WriteAsync(new ControlInput(1, key), stop.Token);
    grant.Allow();
    var permission = await permissions.Reader.ReadAsync(stop.Token);
    await input.Writer.WriteAsync(cursor, stop.Token);
    Check(await localPointer.Task.WaitAsync(stop.Token), "an active controller can use its local pointer");
    await input.Writer.WriteAsync(new ControlInput(permission ^ 1, key), stop.Token);
    await input.Writer.WriteAsync(new ControlInput(permission, key), stop.Token);
    await inputDelivered.Task.WaitAsync(stop.Token);
    Check(receivedInput.Count == 1, "only encrypted input matching the host grant is applied");

    // A stopped viewer cannot send ReleaseAll. Keep TLS open, pause its
    // receipts, then resume with a queued old key before a fresh receipt.
    var beforeStall = Volatile.Read(ref lastVideo);
    Volatile.Write(ref resumeFrom, uint.MaxValue);
    await stalledRelease.Task.WaitAsync(TimeSpan.FromSeconds(2), stop.Token);
    Check(grant.Permission == permission && !viewer.IsCompleted, "feedback stall keeps the session open");
    await input.Writer.WriteAsync(new ControlInput(0, RemoteInput.VideoReceipt(beforeStall)), stop.Token);
    await input.Writer.WriteAsync(new ControlInput(permission, key), stop.Token);
    Volatile.Write(ref resumeFrom, Volatile.Read(ref lastVideo) + 2);
    var fresh = await freshPicture.Task.WaitAsync(stop.Token);
    await input.Writer.WriteAsync(new ControlInput(0, RemoteInput.VideoReceipt(fresh)), stop.Token);
    await input.Writer.WriteAsync(new ControlInput(permission, new RemoteInput(InputKind.LeftDown, 22, 33)), stop.Token);
    await resumed.Task.WaitAsync(stop.Token);
    Volatile.Write(ref resumeFrom, 0);
    Check(receivedInput.Count == 2 && Volatile.Read(ref releases) == 1, "late press suppressed until video receipts resume");
    Console.WriteLine("PASS a silent viewer releases held input without closing the session");

    Volatile.Write(ref resize, 1);
    Check(await permissions.Reader.ReadAsync(stop.Token) == 0 && Volatile.Read(ref releases) == 2,
        "resize releases the held button and suspends control");
    var renewed = await permissions.Reader.ReadAsync(stop.Token);
    Check(renewed != 0 && renewed != permission, "new display receives a distinct control token");
    await input.Writer.WriteAsync(new ControlInput(permission, click.Event), stop.Token);
    await input.Writer.WriteAsync(new ControlInput(renewed, new RemoteInput(InputKind.RightDown, 7, 9)), stop.Token);
    await afterResize.Task.WaitAsync(stop.Token);
    Check(receivedInput.Count == 3, "old-layout click discarded before the fresh click");
    Console.WriteLine("PASS a display change invalidates queued input without disconnecting the viewer");

    grant.Revoke();
    Check(await permissions.Reader.ReadAsync(stop.Token) == 0 && Volatile.Read(ref releases) == 3, "revocation releases held input");
    await input.Writer.WriteAsync(new ControlInput(renewed, key), stop.Token);
    grant.Allow();
    await Task.Delay(200, stop.Token);
    Check(grant.Permission == 0 && receivedInput.Count == 3, "stale input rejected after irrevocable release");
    Console.WriteLine("PASS remote input requires a host grant and revocation blocks stale input");

    stop.Cancel();
    await ObserveStopAsync(server);
    await ObserveStopAsync(viewer);
    Check(Volatile.Read(ref prompts) == 1, "invitation is single-use");
    Console.WriteLine("PASS stopping host terminates the viewer");
}
finally { listener.Stop(); }

using var declinedInvitation = new Invitation();
using var declinedPairing = Pairing.Parse(declinedInvitation.Code);
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
listener = new TcpListener(local, Session.Port);
listener.Start();
try
{
    var server = Session.ShareAsync(listener, local, declinedInvitation, (_, _) => Task.FromResult(false),
        () => throw new Exception("Capture invoked after denial"), deadline.Token);
    await ExpectRejectedAsync(declinedPairing, typeof(InvalidOperationException), deadline.Token);
    await server;
    Console.WriteLine("PASS host denial allows no frame capture");
}
finally { listener.Stop(); }

using var restrictedInvitation = new Invitation();
using var restrictedPairing = Pairing.Parse(restrictedInvitation.Code);
using var restrictedStop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
var otherAddress = IPAddress.Parse(local.ToString() == "192.168.0.222" ? "192.168.0.223" : "192.168.0.222");
listener = new TcpListener(local, Session.Port);
listener.Start();
try
{
    var server = Session.ShareAsync(listener, otherAddress, restrictedInvitation,
        (_, _) => throw new Exception("Unexpected approval for a different source address"),
        () => throw new Exception("Capture invoked for a different source address"), restrictedStop.Token, diagnostics.Enqueue);
    await ExpectRejectedAsync(restrictedPairing, typeof(IOException), restrictedStop.Token, ViewStage.Securing);
    Check(diagnostics.Any(message => message.StartsWith($"Blocked connection from {local}.")), "host reports the actual source address");
    restrictedStop.Cancel();
    await ObserveStopAsync(server);
    Console.WriteLine("PASS wrong source address rejected even with a valid invitation");
}
finally { listener.Stop(); }

using var legacyInvitation = new Invitation();
using var legacyStop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
listener = new TcpListener(local, Session.Port);
listener.Start();
try
{
    int wheelEvents = 0;
    var phoneGrant = new InputGrant(input => { if (input.Kind == InputKind.Wheel) wheelEvents++; }, () => { });
    var androidSizes = new List<(int, int, int, int)>();
    var server = Session.ShareAsync(listener, local, legacyInvitation, (_, _) => Task.FromResult(true),
        () => new VideoFrame(FrameCodec.Jpeg, frame, pointer), legacyStop.Token, grant: phoneGrant,
        readCaret: () => new FramePointer(65534, 1),
        setAndroidVideo: (height60, height120, height, fps) => androidSizes.Add((height60, height120, height, fps)));
    var legacySecret = Convert.FromBase64String(legacyInvitation.Code.Replace('-', '+').Replace('_', '/'));
    try
    {
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(local, Session.Port, legacyStop.Token);
        using var tls = new SslStream(client.GetStream(), false, (_, cert, _, _) => cert is not null
            && CryptographicOperations.FixedTimeEquals(cert.GetCertHash(HashAlgorithmName.SHA256), legacySecret.AsSpan(16)));
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = local.ToString() },
            legacyStop.Token);
        var hello = new byte[20];
        "LNS3"u8.CopyTo(hello);
        legacySecret.AsSpan(0, 16).CopyTo(hello.AsSpan(4));
        await tls.WriteAsync(hello, legacyStop.Token);
        CryptographicOperations.ZeroMemory(hello);
        var approvedHeader = new byte[13];
        await tls.ReadExactlyAsync(approvedHeader, legacyStop.Token);
        Check(approvedHeader[0] == 1 && BinaryPrimitives.ReadUInt32BigEndian(approvedHeader.AsSpan(1)) == frame.Length,
            "legacy viewer gets the original frame header");
        var legacyFrame = new byte[frame.Length];
        await tls.ReadExactlyAsync(legacyFrame, legacyStop.Token);
        Check(legacyFrame.SequenceEqual(frame), "legacy frame payload");

        // The phone requests the extra position only after opening its keyboard.
        phoneGrant.Allow();
        var preference = new byte[RemoteInput.WireSize];
        new RemoteInput((InputKind)43, 720, 120).Write(preference, 0);
        await tls.WriteAsync(preference, legacyStop.Token);
        new RemoteInput((InputKind)42, 2160, 1440).Write(preference, 0);
        await tls.WriteAsync(preference, legacyStop.Token);
        await tls.WriteAsync(preference, legacyStop.Token);
        new RemoteInput(InputKind.PointerOverlay).Write(preference, 0);
        await tls.WriteAsync(preference, legacyStop.Token);
        // Replay one second of 120 Hz relay traffic as a single TLS burst.
        // Reuse the first frame so no receipt acknowledges an unsent picture.
        using var burst = new MemoryStream();
        for (int i = 0; i < 120; i++)
        {
            new RemoteInput(InputKind.VideoArrived, 0, 1).Write(preference, 0);
            burst.Write(preference);
            if (i % 3 == 0)
            {
                RemoteInput.VideoReceipt(1).Write(preference, 0);
                burst.Write(preference);
            }
            new RemoteInput(InputKind.Wheel, 30).Write(preference, phoneGrant.Permission);
            burst.Write(preference);
        }
        await tls.WriteAsync(burst.ToArray(), legacyStop.Token);
        new RemoteInput(InputKind.TrackCaret, 1).Write(preference, 0);
        await tls.WriteAsync(preference, legacyStop.Token);
        var header = new byte[12];
        bool sawCaret = false;
        while (true)
        {
            await tls.ReadExactlyAsync(header, legacyStop.Token);
            uint flags = BinaryPrimitives.ReadUInt32BigEndian(header);
            bool hasPointer = (flags & 0x4000_0000) != 0, hasCaret = (flags & 0x0800_0000) != 0;
            if (hasPointer) await tls.ReadExactlyAsync(legacyFrame, legacyStop.Token);
            if (hasCaret)
            {
                Check(hasPointer && BinaryPrimitives.ReadUInt16BigEndian(legacyFrame) == pointer.X,
                    "caret does not replace the pointer");
                await tls.ReadExactlyAsync(legacyFrame, legacyStop.Token);
                Check(BinaryPrimitives.ReadUInt32BigEndian(legacyFrame) == 0xfffe0001, "normalized caret coordinates");
            }
            await tls.ReadExactlyAsync(legacyFrame, legacyStop.Token);
            Check(legacyFrame.SequenceEqual(frame), "caret header preserves payload alignment");
            if (sawCaret && BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(4)) == 0)
            {
                Check(!hasCaret, "revocation stops caret sharing");
                break;
            }
            if (hasCaret) { sawCaret = true; phoneGrant.Revoke(); }
        }
    }
    finally
    {
        CryptographicOperations.ZeroMemory(legacySecret);
        legacyStop.Cancel();
        await ObserveStopAsync(server);
    }
    Check(androidSizes.SequenceEqual([(2160, 1440, 720, 120)]), "Android sends a separate target and decoder limits once per connection");
    Check(wheelEvents == 120, "Relay arrivals do not starve 120 Hz wheel input");
    Console.WriteLine("PASS viewers without cursor capability keep the original frame format");
}
finally { listener.Stop(); }

Check(VideoProfile.Desktop(1600, 900) is { Height: 1080, FramesPerSecond: 60 }
    && VideoProfile.Desktop(2560, 1440) is { Height: 1440, FramesPerSecond: 60 }
    && VideoProfile.Desktop(3840, 2160) is { Height: 2160, FramesPerSecond: 60 }
    && VideoProfile.Desktop(5120, 2880).Width == 3840, "Native desktop profile selection");
var uhd = VideoProfile.Choices.Single(p => p.Hevc444 && !p.Scroll && p.Width == 3840 && p.FramesPerSecond == 120);
Check(uhd.Height == 2160 && uhd.EncoderBitrate(true, 120) == 72_000_000
    && uhd.EncoderBitrate(false, 120) == 36_000_000 && uhd.EncoderBitrate(true, 60) == 36_000_000,
    "4K120 keeps its full per-frame budget only on a capable HEVC connection");
Check(uhd.ForAndroid(2160, 2160) is { Width: 3840, Height: 2160, FramesPerSecond: 120, Hevc444: false }
    && uhd.ForAndroid(2160, 1440) is { Height: 2160, FramesPerSecond: 60 }
    && uhd.ForAndroid(1080, 1080) is { Height: 1080, FramesPerSecond: 120 }
    && VideoProfile.AndroidChoices.Single(p => p.Height == 720 && p.FramesPerSecond == 30)
        .ForAndroid(2160, 2160) is { Width: 1280, Height: 720, FramesPerSecond: 30 }
    && uhd.Hevc444 && uhd.FramesPerSecond == 120, "Android caps preserve the Windows profile");
var hdPhone = VideoProfile.AndroidChoices.Single(p => p.Height == 1080 && p.FramesPerSecond == 60);
Check(hdPhone.ForAndroid(2160, 1440, 2160, 120) is { Height: 2160, FramesPerSecond: 60 }
    && hdPhone.ForAndroid(2160, 2160, 2160, 120, limitToProfile: true) == hdPhone
    && hdPhone.ForAndroid(1080, 720, 720, 120) is { Height: 720, FramesPerSecond: 120 }
    && hdPhone.ForAndroid(1080, 720, 0, 30) is { Height: 1080, FramesPerSecond: 30 }
    && !new RemoteInput(InputKind.AndroidTarget, 1440, 255).IsValid
    && !new RemoteInput(InputKind.AndroidTarget, 4000, 60).IsValid,
    "Android quality requests respect explicit PC limits and decoder support");

foreach (int targetRate in new[] { 60, 120 })
{
    var desktop = VideoProfile.Choices.Single(p => p.Hevc444 && !p.MixedText && p.Height == 1080 && p.FramesPerSecond == targetRate);
    var live = new VideoAdaptation(desktop);
    live.EncoderStarted(desktop.Bitrate / 1_000_000, canAdjustBitrate: false);
    Feed(live, FrameCodec.Hevc444, TimeSpan.FromMilliseconds(1), 1, 60);
    Check(live.FramesPerSecond == targetRate && live.BitrateMbps == (targetRate == 120 ? 32 : 16),
        $"fixed-rate HEVC retains the {targetRate} fps profile's startup bitrate");
    var startMbps = live.BitrateMbps;
    live.EncoderStarted(startMbps, canAdjustBitrate: true);
    Feed(live, FrameCodec.H264, TimeSpan.FromMilliseconds(1), 12, 12);
    Check(live.BitrateMbps < startMbps && live.FramesPerSecond == targetRate,
        "H.264 following fixed-rate HEVC tries bitrate before reducing cadence");
    var highRate = VideoProfile.Choices.Single(profile => profile.UseGpu && !profile.Hevc444 && profile.FramesPerSecond == targetRate);
    var highRatePolicy = new VideoAdaptation(highRate);
    Feed(highRatePolicy, FrameCodec.H264, TimeSpan.FromMilliseconds(1), 1, 60);
    Check(highRatePolicy.FramesPerSecond == targetRate, $"healthy delivery retains the {targetRate} fps cap");
    Feed(highRatePolicy, FrameCodec.Jpeg, TimeSpan.FromMilliseconds(1), 1, 60);
    Check(highRatePolicy.FramesPerSecond == 20, "GPU fallback retains the JPEG limit");

    using var fastInvitation = new Invitation();
    using var fastPairing = Pairing.Parse(fastInvitation.Code);
    using var fastStop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    listener = new TcpListener(local, Session.Port);
    listener.Start();
    try
    {
        int pacingWaits = 0;
        using var frameTimer = OperatingSystem.IsWindows() ? FramePacingTimer.TryCreate() : null;
        var server = Session.ShareAsync(listener, local, fastInvitation, (_, _) => Task.FromResult(true),
            () => new VideoFrame(FrameCodec.H264, frame), fastStop.Token, framesPerSecond: targetRate,
            waitForFrame: (delay, token) => {
                pacingWaits++;
                if (frameTimer is not null) return frameTimer.WaitAsync(delay, token);
                return new ValueTask(Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(delay.TotalMilliseconds)), token));
            });
        var completed = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;
        long began = 0;
        var viewer = Session.ViewAsync(local, fastPairing, () => { }, _ => {
            int next = ++count;
            if (next == 1) began = Stopwatch.GetTimestamp();
            if (next == 31) completed.TrySetResult(30 / Stopwatch.GetElapsedTime(began).TotalSeconds);
            return ValueTask.CompletedTask;
        }, fastStop.Token);
        var rate = await completed.Task.WaitAsync(fastStop.Token);
        fastStop.Cancel();
        await ObserveStopAsync(server);
        await ObserveStopAsync(viewer);
        Check(pacingWaits > 0, "the host uses the injected frame timer while streaming");
        Check(rate > targetRate * 0.72 && rate < targetRate * 1.14,
            $"{targetRate} fps transport profile delivered {rate:0.0} fps");
        Console.WriteLine($"PASS {targetRate} fps transport pacing ({rate:0.0} fps with synthetic frames)");
    }
    finally { listener.Stop(); }
}

await PairedDeviceTests.RunAsync(local, frame);

async Task ExpectRejectedAsync(Pairing pairing, Type type, CancellationToken? token = null, ViewStage? expectedStage = null)
{
    var stage = ViewStage.Connecting;
    try
    {
        await Session.ViewAsync(local, pairing, () => throw new Exception("Unexpected approval"),
            _ => throw new Exception("Unexpected frame"), token ?? stop.Token, (next, _) => stage = next);
    }
    catch (Exception error) when (type.IsAssignableFrom(error.GetType()))
    {
        Check(expectedStage is null || stage == expectedStage, $"Expected failure during {expectedStage}, got {stage}.");
        return;
    }
    throw new Exception("Expected rejection.");
}

static void ExpectFormat(Action validate)
{
    try { validate(); }
    catch (FormatException) { return; }
    throw new Exception("Expected validation failure.");
}

static async Task ObserveStopAsync(Task task)
{
    try { await task.WaitAsync(TimeSpan.FromSeconds(4)); }
    catch (Exception error) when (error is OperationCanceledException or IOException) { }
}

static void Check(bool condition, string description)
{
    if (!condition) throw new Exception(description);
}

static void Feed(VideoAdaptation policy, FrameCodec codec, TimeSpan write, int? pending, int samples)
{
    for (int i = 0; i < samples; i++)
        policy.Observe(new VideoDelivery(codec, write, pending));
}

sealed class HeldCopy : MemoryStream
{
    public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken stop = default)
    {
        Started.TrySetResult();
        await Release.Task.WaitAsync(stop);
        await base.WriteAsync(data, stop);
    }
}

sealed class TestFrame : IDisposable
{
    public bool Disposed { get; private set; }

    public void Dispose() => Disposed = true;
}

sealed class TestClock : TimeProvider
{
    private long timestamp;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => timestamp;
    public void Advance(TimeSpan amount) => timestamp += amount.Ticks;
}
