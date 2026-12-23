using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Arcsec;

// One motion worker per round. The clock starts on the first encrypted video
// datagram. Negotiation time and changes in the encoder's frame rate don't
// move the windows. Relay video and the station control channel stay live.
internal sealed class DriveReplay
{
    enum Effect { Queue, Loss, Receipts }
    readonly record struct Window(int Start, int Length, Effect Kind);

    // Selected arrival gaps and sender waits, in milliseconds. Later episodes
    // are moved into one sample. Loss windows are probes of recovery under
    // silence, not estimates of how many packets the carrier actually lost.
    static readonly Window[] Drive = [
        new(  5421, 229, Effect.Receipts), new( 8764, 255, Effect.Receipts),
        new( 11221, 123, Effect.Receipts), new(11373, 176, Effect.Receipts),
        new( 11970, 121, Effect.Receipts), new(12127, 203, Effect.Receipts),
        new( 21166, 676, Effect.Loss),
        new( 32000, 153, Effect.Loss),
        new( 42249, 123, Effect.Receipts),
        new( 49000, 170, Effect.Loss),
        new( 59898, 120, Effect.Receipts),
        new( 61747, 170, Effect.Queue),
        new( 67915, 190, Effect.Receipts),
        new( 74100, 249, Effect.Queue),
        new( 77791, 240, Effect.Queue),
        new( 79749, 256, Effect.Receipts), new(80354, 214, Effect.Receipts),
        new( 81060, 321, Effect.Receipts), new(81570, 275, Effect.Receipts),
        new( 88000, 746, Effect.Receipts),
        new( 96500, 421, Effect.Loss),
        new(104810, 190, Effect.Queue)
    ];

    internal static readonly DriveReplay Current = new(Drive);
    readonly Window[] windows;
    readonly Queue<byte[]> held = new();
    long origin;
    int seen, queued, dropped, waits, overflow, released;
    int stopAge;
    string byteStop = "";
    string? firstTen;
    string? lastBridge;
    Task drain = Task.CompletedTask;
    bool draining;

    DriveReplay(Window[] windows) => this.windows = windows;
    long Millis => Volatile.Read(ref origin) == 0 ? -1 : (long)Stopwatch.GetElapsedTime(origin).TotalMilliseconds;

    int Active(long ms)
    {
        if (ms < 0 || ms >= windows[^1].Start + windows[^1].Length) return -1;
        for (int i = 0; i < windows.Length && ms >= windows[i].Start; ++i)
            if (ms < windows[i].Start + windows[i].Length) return i;
        return -1;
    }

    // Do not block the sender behind a simulated downlink queue. Copy the
    // encrypted bytes because the next parity packet can reuse the buffer.
    internal ValueTask<int> SendAsync(UdpClient socket, ReadOnlyMemory<byte> data, CancellationToken stop)
    {
        if (Volatile.Read(ref origin) == 0) Interlocked.CompareExchange(ref origin, Stopwatch.GetTimestamp(), 0);
        int i = Active(Millis);
        if (i >= 0 && windows[i].Kind == Effect.Loss)
        {
            Interlocked.Or(ref seen, 1 << i);
            Interlocked.Increment(ref dropped);
            return ValueTask.FromResult(data.Length);
        }
        lock (held)
        {
            bool delay = i >= 0 && windows[i].Kind == Effect.Queue;
            if (drain.IsFaulted || drain.IsCanceled) drain.GetAwaiter().GetResult();
            if (!draining && !delay) return socket.SendAsync(data, stop);
            if (held.Count >= 512) ++overflow;
            else
            {
                held.Enqueue(data.ToArray());
                ++queued;
                if (delay) Interlocked.Or(ref seen, 1 << i);
                if (!draining)
                {
                    draining = true;
                    drain = ReleaseAsync(socket, windows[i], stop);
                }
            }
            return ValueTask.FromResult(data.Length);
        }
    }

    async Task ReleaseAsync(UdpClient socket, Window window, CancellationToken stop)
    {
        await UntilEndAsync(window, stop);
        while (true)
        {
            byte[] packet;
            lock (held)
            {
                if (held.Count == 0)
                {
                    draining = false;
                    return;
                }
                packet = held.Dequeue();
            }
            await socket.SendAsync(packet.AsMemory(), stop);
            Interlocked.Increment(ref released);
        }
    }

    internal ValueTask ReceiptAsync(CancellationToken stop)
    {
        int i = Active(Millis);
        if (i < 0 || windows[i].Kind != Effect.Receipts) return ValueTask.CompletedTask;
        Interlocked.Or(ref seen, 1 << i);
        Interlocked.Increment(ref waits);
        return UntilEndAsync(windows[i], stop);
    }

    async ValueTask UntilEndAsync(Window w, CancellationToken stop)
    {
        while (w.Start + w.Length - Millis is > 0 and var remaining)
            await Task.Delay((int)remaining, stop);
    }

    internal void ByteStop(uint frame, int age, long projected, long budget)
    {
        if (age <= stopAge) return;
        stopAge = age;
        byteStop = $" byteStop={frame}/{age}/{projected}/{budget}";
    }

    // Match the first ten-picture probe decision to the phone's frame ID.
    // The pending count in the picture header comes from an earlier write.
    internal void FirstTenPending(uint frame, int probes, int age, int interval) =>
        firstTen ??= $" tenPending={frame}/{probes}/{age}/{interval}";

    internal void Bridged(uint frame) => lastBridge = $" lastBridge={frame}";

    internal void Record()
    {
        var root = Directory.GetParent(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        if (root == null || !File.Exists(Path.Combine(root.FullName, "station.run"))) return;
        var host = root.GetDirectories("reports").Single().GetFiles("???.host").MaxBy(f => f.Name);
        if (host == null || File.ReadAllText(host.FullName).Trim() != FileVersionInfo.GetVersionInfo(Environment.ProcessPath!).ProductVersion) return;
        string line = $"drive=v1 base={DriveBase.Number} ms={Millis} mask={seen:X}/{(1 << windows.Length)-1:X} " +
                      $"queued={queued} released={released} overflow={overflow} dropped={dropped} waits={waits}{byteStop}{firstTen}{lastBridge}";
        File.WriteAllText(Path.ChangeExtension(host.FullName, ".drive"), line);
    }

    // The same executable can check its schedule and real socket behavior
    // without starting a station, opening a desktop or contacting the phone.
    internal static async Task CheckAsync()
    {
        // A delayed return path may keep moving without spending the
        // repair reserve or allowing unlimited sends without feedback.
        if (!FeedbackProbes.Allowed(11, 2, 240, 48_000, 2) ||
            FeedbackProbes.Allowed(17, 2, 240, 48_000, 2) ||
            FeedbackProbes.Allowed(11, 2, 240, 80_000, 2) ||
            FeedbackProbes.Allowed(11, 9, 740, 48_000, 2))
            throw new InvalidDataException("Feedback probe budget");
        if (FeedbackProbes.Allowed(11, 3, 319, 117_866, 3) ||
            !FeedbackProbes.Allowed(11, 3, 319, 117_866, 3, elapsedBudget: true) ||
            FeedbackProbes.Allowed(11, 3, 299, 117_866, 3, elapsedBudget: true) ||
            FeedbackProbes.Allowed(14, 6, 600, 168_751, 3, elapsedBudget: true) ||
            FeedbackProbes.Allowed(14, 6, 600, 192 * 1024 + 1, 4, elapsedBudget: true))
            throw new InvalidDataException("Elapsed feedback probe budget");
        if (FeedbackProbes.Allowed(14, 9, 550, 54_000, 1.75) ||
            !FeedbackProbes.Allowed(14, 9, 550, 54_000, 1.75, true) ||
            FeedbackProbes.Allowed(17, 11, 700, 54_000, 1.75, true) ||
            FeedbackProbes.Allowed(16, 11, 740, 54_000, 1.75, true))
            throw new InvalidDataException("Spare direct slots must preserve repair space and age limit");
        if (!FeedbackProbes.BridgeAllowed(10, 3, 320, 89, 1.25) ||
            FeedbackProbes.BridgeAllowed(12, 3, 320, 89, 1.25) ||
            FeedbackProbes.BridgeAllowed(11, 9, 320, 89, 1.25) ||
            FeedbackProbes.BridgeAllowed(11, 4, 391, 89, 1.25) ||
            FeedbackProbes.BridgeAllowed(10, 3, 320, 145, 1.25))
            throw new InvalidDataException("Low-rate probe must leave time and space for the final successor");
        if (FeedbackProbes.DirectInterval(10, 2, 180, 99) != 40 ||
            FeedbackProbes.DirectInterval(10, 3, 200, 99) != FeedbackProbes.IntervalMs ||
            FeedbackProbes.DirectInterval(10, 3, 200, 100) != 40 ||
            FeedbackProbes.DirectInterval(10, 0, 180, 100) != FeedbackProbes.IntervalMs ||
            FeedbackProbes.DirectInterval(10, 0, 180, 101) != 40 ||
            FeedbackProbes.DirectInterval(11, 1, 180, 101) != FeedbackProbes.IntervalMs ||
            FeedbackProbes.DirectInterval(11, 2, 225, 102) != 40 ||
            FeedbackProbes.DirectInterval(11, 2, 236, 102) != FeedbackProbes.IntervalMs ||
            FeedbackProbes.DirectInterval(10, 2, 244, 103) != 40 ||
            FeedbackProbes.DirectInterval(11, 2, 260, 103) != 40 ||
            FeedbackProbes.DirectInterval(11, 2, 260.1, 103) != FeedbackProbes.IntervalMs ||
            FeedbackProbes.DirectInterval(12, 2, 244, 103) != FeedbackProbes.IntervalMs ||
            FeedbackProbes.DirectInterval(12, 2, 225, 102) != FeedbackProbes.IntervalMs ||
            FeedbackProbes.DirectInterval(10, 1, 236, 101) != FeedbackProbes.IntervalMs ||
            FeedbackProbes.DirectInterval(10, 4, 200, 101) != FeedbackProbes.IntervalMs)
            throw new InvalidDataException("Shorter probe spacing must respect the queue, age and probe limits");
        if (FeedbackProbes.Remaining(20, 60, 13.2) != 7 || FeedbackProbes.Remaining(40, 60, 32) != 24)
            throw new InvalidDataException("Credit elapsed time up to one frame before starting the probe timer");
        var frame = TimeSpan.FromSeconds(1.0 / 60);
        var deadline = TimeSpan.FromMilliseconds(65);
        if (FeedbackProbes.Tick(4 * frame, frame, deadline, true) != deadline ||
            FeedbackProbes.Tick(5 * frame, frame, deadline, true) != null ||
            FeedbackProbes.Tick(4 * frame, frame, deadline, false) != null ||
            FeedbackProbes.Tick(frame, frame, TimeSpan.FromMilliseconds(7), true) != TimeSpan.FromMilliseconds(7))
            throw new InvalidDataException("Finish a timed probe once, at its exact deadline");
        if (!FeedbackProbes.RelayAllowed(5, 0, 100, 28_000, 3) ||
            FeedbackProbes.RelayAllowed(6, 1, 145, 37_000, 3) ||
            FeedbackProbes.RelayAllowed(8, 3, 235, 35_000, 3) ||
            FeedbackProbes.RelayAllowed(5, 0, 310, 20_000, 3))
            throw new InvalidDataException("Relay feedback probe budget");
        if (!FeedbackProbes.RelayAllowed(6, 0, 100, 43_750, 3, reserve: true) ||
            FeedbackProbes.RelayAllowed(8, 2, 190, 60_001, 3, reserve: true) ||
            FeedbackProbes.RelayAllowed(6, 0, 100, 43_750, 1.5, reserve: true))
            throw new InvalidDataException("Relay successor reserve");
        for (int i = 0; i < Drive.Length; ++i)
        {
            var w = Drive[i];
            if (Current.Active(w.Start) != i || Current.Active(w.Start + w.Length - 1) != i ||
                Current.Active(w.Start + w.Length) == i) throw new InvalidDataException("Drive window");
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = limit.Token;
        using var rx = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var tx = new UdpClient(AddressFamily.InterNetwork);
        tx.Connect((IPEndPoint)rx.Client.LocalEndPoint!);
        var q = new DriveReplay([new(0, 100, Effect.Queue)]);
        byte[] data = [1];
        await q.SendAsync(tx, data, ct);
        data[0] = 2;
        await q.SendAsync(tx, data, ct);
        if (rx.Available != 0 || (await rx.ReceiveAsync(ct)).Buffer[0] != 1 ||
            (await rx.ReceiveAsync(ct)).Buffer[0] != 2 || q.Millis < 100) throw new InvalidDataException("Queue");
        await q.drain;
        var loss = new DriveReplay([new(0, 60, Effect.Loss)]);
        await loss.SendAsync(tx, new byte[] {3}, ct);
        var ack = new DriveReplay([new(0, 80, Effect.Receipts)]);
        await ack.SendAsync(tx, new byte[] {4}, ct);
        await ack.ReceiptAsync(ct);
        await loss.SendAsync(tx, new byte[] {5}, ct);
        if ((await rx.ReceiveAsync(ct)).Buffer[0] != 4 || (await rx.ReceiveAsync(ct)).Buffer[0] != 5 ||
            loss.dropped != 1 || ack.waits != 1 || ack.Millis < 80 || q.released != 2 || Current.Millis != -1)
            throw new InvalidDataException("Loss or receipt timing");

        // Exercise the compiled sender and every scheduled window. Advance
        // past the clean intervals only, keeping the actual hold durations.
        using var video = new DirectVideo(tx, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        foreach (var w in Drive)
        {
            Current.origin = Stopwatch.GetTimestamp() - w.Start * Stopwatch.Frequency / 1000;
            await video.SendAsync(ReadOnlyMemory<byte>.Empty, data, 60, ct, hevc: true);
            await Current.ReceiptAsync(ct);
            if (w.Kind != Effect.Loss) await rx.ReceiveAsync(ct);
            if (w.Kind == Effect.Queue) await Current.drain;
            if (w.Kind != Effect.Loss && Current.Millis < w.Start + w.Length)
                throw new InvalidDataException("Early release");
        }
        if (Current.seen != (1 << Drive.Length) - 1 || Current.overflow != 0 ||
            Current.queued != Current.released || Current.dropped != Drive.Count(w => w.Kind == Effect.Loss))
            throw new InvalidDataException("Incomplete drive");
    }
}
