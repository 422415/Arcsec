namespace Arcsec;

public readonly record struct VideoDelivery(FrameCodec Codec, TimeSpan WriteTime, int? PendingFrames,
    TimeSpan? ReceiptTime = null)
{
    public bool AcceptsSparseVideo { get; init; }
    public bool AcceptsMixedText { get; init; }
    public bool AcceptsLargeMixedText { get; init; }
    public bool AcceptsScroll { get; init; }
    public TimeSpan? BaselineReceiptTime { get; init; }
    public TimeSpan? LatestReceiptTime { get; init; }
    public TimeSpan? OldestPendingAge { get; init; }
    public uint ReceiptNumber { get; init; }
    public TimeSpan PacingTime { get; init; }
    public int PictureBytes { get; init; }
    public int WireBytes { get; init; }
    public TimeSpan SendInterval { get; init; }
    public bool WaitedForRoom { get; init; }
    public bool RelayFallback { get; init; }
    public bool DirectMedia { get; init; }
    public bool Scrolling { get; init; }
    public int WindowsSurfaces { get; init; }
    public bool SharedPause { get; init; }

    // Use the measured path. An Internet session can run entirely on home
    // Wi-Fi, and the same phone can move back to cellular during a session.
    internal bool FastFeedback => DirectMedia && ReceiptNumber != 0 && PendingFrames is >= 0 and <= 2 &&
        BaselineReceiptTime is { TotalMilliseconds: <= 10 } && ReceiptTime is { TotalMilliseconds: <= 15 } &&
        LatestReceiptTime is { TotalMilliseconds: <= 15 } && !WaitedForRoom && !SharedPause;

    // A fast virtual display can put five or six frames in flight during
    // one normal cellular round trip. A 30 Hz source needs far fewer.
    internal int MobilePendingLimit => SendInterval.TotalMilliseconds is > 0 and < 16 &&
        BaselineReceiptTime is { TotalMilliseconds: > 10 and <= 75 } baseline
        ? Math.Clamp((int)Math.Ceiling(baseline.TotalMilliseconds / Math.Max(1000.0 / 120, SendInterval.TotalMilliseconds)), 4, 6) : 4;

    internal bool TimelyMobileFeedback => DirectMedia && ReceiptNumber != 0 && PendingFrames >= 0 && PendingFrames <= MobilePendingLimit &&
        BaselineReceiptTime is { TotalMilliseconds: > 10 and <= 75 } baseline &&
        LatestReceiptTime is { TotalMilliseconds: > 0 and <= 90 } latest &&
        (latest - baseline).TotalMilliseconds < 20 && OldestPendingAge is not { TotalMilliseconds: > 100 } &&
        !WaitedForRoom && !SharedPause;

    // A local link can go from a 5 ms ACK to a queue of a dozen frames
    // before the smoothed RTT crosses 65 ms. Check outstanding work too.
    internal bool LocalQueueGrowing => DirectMedia && ReceiptNumber != 0 && PendingFrames >= 2 &&
        BaselineReceiptTime is { } baseline &&
        ((PendingFrames >= 3 && OldestPendingAge?.TotalMilliseconds >= baseline.TotalMilliseconds + 16) ||
         (LatestReceiptTime?.TotalMilliseconds >= baseline.TotalMilliseconds + 18 &&
          ReceiptTime?.TotalMilliseconds >= baseline.TotalMilliseconds + 8));
}

/// <summary>Adjusts encoding targets from delivery pressure without counting stationary content as low bandwidth.</summary>
public sealed class VideoAdaptation(VideoProfile profile, bool internet = false)
{
    public const int InitialBitrateMbps = 16;
    public const int InternetStartupMbps = 3;
    public const int InternetBitrateMbps = 5;
    internal const int MobileScrollMbps = 8;
    private const int Mobile4KMbps = 12;
    public const int MaximumBitrateMbps = 36;
    public const int MinimumBitrateMbps = 3;
    private const int EmergencyBitrateMbps = 2;
    private const double FullSizeHevcFloorMbps = 1.5;
    internal const int RisingDelayMs = 25;
    private const int WindowSize = 12;
    private int framesMeasured, congested, blocked, clear, clearReceipts, stableWindows, congestedWindows;
    private int risingDelay, stalledPictures;
    private int flushRemaining;
    private double previousExtra;
    private bool queueGrew;
    private double outageRemainingMs, backoffMs;
    private bool inOutage, clusteredOutage, cautiousIncrease, recoveringHighRate;
    private FrameCodec? previousCodec;
    public bool CanAdjustBitrate { get; private set; } = true;
    public bool DeferHevcProbesDuringBackoff { get; init; }

    public bool ReducedResolution { get; private set; }
    public int FramesPerSecond { get; private set; } = profile.FramesPerSecond;
    public double BitrateMbps { get; private set; } = internet ? InternetStartupMbps : profile.Bitrate / 1_000_000;
    private long windowBytes, windowWireBytes;
    private int scrollPictures, fastReceipts, timelyScrollReceipts;
    private int sourcePictures, sourceUpdates, fastUpdates, detailPictures;
    private double sourceSeconds, mobileLoad, pictureFactor = 1;
    private bool scrollHeadroom;
    private int localPressure, localRecovery;
    private double windowSeconds, fullSizeMbps, overheadMbps;
    private bool onBackup, wasDirect;
    private double returnMbps;
    private int relayPictures;
    private uint lastReceipt;
    private int? jpegQuality;
    public int JpegQuality => jpegQuality ?? (int)profile.JpegQuality;

    // Capability belongs to this encoder. Keep the current frame limit on a
    // codec switch, but discard any target the previous encoder rejected.
    public void EncoderStarted(double bitrateMbps, bool canAdjustBitrate)
    {
        BitrateMbps = bitrateMbps;
        CanAdjustBitrate = canAdjustBitrate;
        ResetMobileDetail();
    }

    private void ResetMobileDetail()
    {
        mobileLoad = 0;
        pictureFactor = 1;
        detailPictures = fastUpdates = 0;
        scrollHeadroom = false;
    }

    public void UseFrameRateOnly() => CanAdjustBitrate = false;

    private bool Adaptive4K120 => internet && CanAdjustBitrate && previousCodec == FrameCodec.Hevc420 &&
        profile.Height == 2160 && profile.FramesPerSecond == 120;

    // Media Foundation divides the mean rate by the negotiated 120 fps even
    // when WGC supplies 30 pictures/s. Only change the encoder's allowance.
    // The sender, queue and diagnostics continue to use BitrateMbps.
    public double EncoderMbps(bool settling)
    {
        double factor = settling && detailPictures > 0 ? 6 : pictureFactor;
        // A fast swipe can also leave room for one sharper idle refresh.
        if (scrollHeadroom) factor = settling ? 3 : 1.25;
        // The encoder still divides by 120 after we slow the capture timer.
        // Spend 75% of the wire target on pictures, leaving room for repairs.
        if (Adaptive4K120 && wasDirect && FramesPerSecond < 120)
            factor = Math.Clamp(.75 * profile.FramesPerSecond / FramesPerSecond, 1, 3);
        return Math.Min(MaximumBitrateMbps, BitrateMbps * factor);
    }

    public void Observe(VideoDelivery delivery)
    {
        int fpsLimit = profile.UseGpu && delivery.Codec == FrameCodec.Jpeg ? 20 : profile.FramesPerSecond;
        int jpegLimit = profile.UseGpu ? 92 : Math.Min(94, (int)profile.JpegQuality + 4);
        if (delivery.Codec != previousCodec)
        {
            ResetMobileDetail();
            if (previousCodec is FrameCodec.H264 or FrameCodec.Hevc444 or FrameCodec.Hevc420 && delivery.Codec == FrameCodec.Jpeg)
                jpegQuality = 88;
            if (delivery.Codec is not (FrameCodec.H264 or FrameCodec.Hevc420)) ReducedResolution = false;
            previousCodec = delivery.Codec;
            clearReceipts = 0;
            localPressure = localRecovery = 0;
            flushRemaining = risingDelay = stalledPictures = 0;
            outageRemainingMs = backoffMs = 0;
            inOutage = clusteredOutage = cautiousIncrease = recoveringHighRate = false;
            wasDirect = false;
            returnMbps = 0;
            FramesPerSecond = Math.Min(FramesPerSecond, fpsLimit);
            framesMeasured = congested = blocked = clear = stableWindows = congestedWindows = 0;
            windowBytes = 0;
            fullSizeMbps = overheadMbps = 0;
        }
        bool preferMotion = fpsLimit >= 60 && delivery.Codec is FrameCodec.H264 or FrameCodec.Hevc420;
        double period = 1000.0 / FramesPerSecond;
        double write = delivery.WriteTime.TotalMilliseconds;
        // Both local UDP and Internet datagrams use the packet pacer. Its
        // measurement excludes scheduler overruns and time in socket writes.
        if (delivery.DirectMedia) write = Math.Max(0, write - delivery.PacingTime.TotalMilliseconds);
        if (framesMeasured == 0) fastReceipts = 0;
        bool newReceipt = delivery.ReceiptNumber == 0 || delivery.ReceiptNumber != lastReceipt;
        lastReceipt = delivery.ReceiptNumber;
        if (newReceipt && delivery.FastFeedback && write < period * .5 &&
            delivery.SendInterval.TotalMilliseconds is > 0 and <= 25) fastReceipts++;
        framesMeasured++;
        double receipt = delivery.ReceiptTime?.TotalMilliseconds ?? 0;
        if (internet && delivery.Codec is FrameCodec.H264 or FrameCodec.Hevc420)
        {
            // Start a new budget at the first picture delivered on the relay.
            // Keep the encoder and its reference chain alive across transitions.
            bool fromDirect = wasDirect;
            wasDirect = delivery.DirectMedia;
            if (onBackup != delivery.RelayFallback)
            {
                ResetMobileDetail();
                onBackup = delivery.RelayFallback;
                clearReceipts = 0;
                flushRemaining = risingDelay = stalledPictures = 0;
                outageRemainingMs = backoffMs = 0;
                inOutage = clusteredOutage = cautiousIncrease = recoveringHighRate = false;
                framesMeasured = congested = blocked = clear = stableWindows = congestedWindows = 0;
                windowBytes = 0;
                fullSizeMbps = overheadMbps = 0;
                if (onBackup)
                {
                    // During a short handoff use smaller pictures at the
                    // current cadence. Start an untested relay conservatively.
                    relayPictures = 1;
                    returnMbps = fromDirect ? Math.Min(BitrateMbps, InternetBitrateMbps) : 0;
                    if (CanAdjustBitrate)
                    {
                        // A 3 Mb/s cap does nothing on an already thin route.
                        // Leave space for replay while the relay takes over.
                        BitrateMbps = fromDirect && delivery.Codec == FrameCodec.Hevc420 && fpsLimit >= 50 &&
                            BitrateMbps is > 1 and <= EmergencyBitrateMbps
                            ? BitrateMbps - .25 : Math.Min(BitrateMbps, MinimumBitrateMbps);
                    }
                    if (!fromDirect || !CanAdjustBitrate) FramesPerSecond = Math.Min(FramesPerSecond, 30);
                }
                else
                {
                    if (!delivery.DirectMedia) FramesPerSecond = Math.Min(fpsLimit, 60);
                    // A sustained HEVC detour invalidates the old quality
                    // estimate even well past startup. Rebuild it on UDP.
                    bool settling = delivery.DirectMedia && delivery.Codec == FrameCodec.Hevc420 &&
                        fpsLimit >= 50 && relayPictures >= WindowSize;
                    if (settling) outageRemainingMs = 3000;
                    if (CanAdjustBitrate) BitrateMbps = !settling && relayPictures < 60 && returnMbps > 0
                        ? returnMbps : Math.Min(BitrateMbps, InternetBitrateMbps);
                }
                return;
            }
            if (onBackup) relayPictures++;

            // Delay above this route's own floor indicates queue growth. A full
            // send window also catches outages before the smoothed ACK catches up.
            // Count each late receipt once. A single radio pause may otherwise
            // show up in many successive samples of the moving average.
            double sample = delivery.LatestReceiptTime?.TotalMilliseconds ?? receipt;
            double extra = sample - (delivery.BaselineReceiptTime?.TotalMilliseconds ?? sample);
            bool directHevc = delivery.DirectMedia && delivery.Codec == FrameCodec.Hevc420 && fpsLimit >= 50;
            bool tradeCadence = Adaptive4K120 && delivery.DirectMedia && FramesPerSecond > 30 &&
                BitrateMbps <= InternetStartupMbps;
            double outageFloor = directHevc && !ReducedResolution ? FullSizeHevcFloorMbps : 1;
            // At 60 fps two complete measurement windows cost 400 ms. When
            // several more pictures than the route normally carries are in
            // flight, act on two distinct late receipts or a full send window.
            // A 120 Hz capture cap can produce just 30 updates/s, or fewer
            // during idle. A three-second hold must not take 360 pictures.
            double elapsedMs = delivery.SendInterval > TimeSpan.Zero ? delivery.SendInterval.TotalMilliseconds : period;
            backoffMs = Math.Max(0, backoffMs - elapsedMs);
            outageRemainingMs = Math.Max(0, outageRemainingMs - elapsedMs);
            bool stalled = false;
            bool flushing = false;
            if (framesMeasured == 1) queueGrew = false;
            if (delivery.DirectMedia && delivery.BaselineReceiptTime is { } floor && CanAdjustBitrate)
            {
                int inFlight = (int)Math.Ceiling(floor.TotalMilliseconds / period);
                int queued = (delivery.PendingFrames ?? 0) - inFlight;
                // A shared outage can be confirmed a receipt after the window
                // filled. Do not count a draining backlog as fresh congestion.
                // Pause quality increases too, until clear motion is measured.
                if (directHevc && delivery.SharedPause && newReceipt &&
                    (risingDelay == 0 || extra < previousExtra))
                {
                    flushRemaining = 6;
                    stableWindows = 0;
                }
                else if (!newReceipt || extra >= previousExtra || delivery.WaitedForRoom)
                    flushRemaining = 0;
                if (flushRemaining > 0)
                {
                    flushing = true;
                    flushRemaining--;
                    if (queued <= 1 || extra < RisingDelayMs) flushRemaining = 0;
                }
                previousExtra = extra;
                // When acknowledgments stop altogether the last sample still
                // looks healthy. Act before the window fills, but only if the
                // queue has grown and its oldest picture is overdue.
                stalled = !flushing && queued >= 3 && delivery.OldestPendingAge is { } age &&
                    (age - floor).TotalMilliseconds >= Math.Max(35, 2 * period);
                stalledPictures = stalled ? stalledPictures + 1 : 0;
                if (newReceipt) risingDelay = !flushing && extra >= RisingDelayMs && queued >= 2 ? risingDelay + 1 : 0;
                if (risingDelay >= 2) queueGrew = true;
                // A 200 ms radio pause can end between two congestion
                // windows. Count distinct outages only after the queue drains.
                // A wait can end with just one late ACK outstanding. Include
                // the time we actually stopped sending in that case.
                double outageMs = Math.Max(90, 4 * period);
                bool longWait = delivery.WaitedForRoom && (delivery.SendInterval - floor).TotalMilliseconds >= outageMs;
                // A recovered queue can look clear by the end of this window.
                // Test a smaller first increase after a direct HEVC stall.
                if (!flushing && directHevc && delivery.WaitedForRoom && delivery.SendInterval.TotalMilliseconds >= outageMs)
                    cautiousIncrease = queueGrew = true;
                if (queued <= 1 && newReceipt && !longWait) inOutage = false;
                if (!flushing && !inOutage && (longWait || (queued >= 4 && delivery.OldestPendingAge is { } oldest &&
                    (oldest - floor).TotalMilliseconds >= outageMs)))
                {
                    // Full-size HEVC needs room for motion after a pause. Only
                    // sustained congestion across windows can cut below this floor.
                    if (outageRemainingMs > 0 && backoffMs == 0 &&
                        BitrateMbps > outageFloor && BitrateMbps <= InternetBitrateMbps)
                    {
                        BitrateMbps = BitrateMbps > MinimumBitrateMbps
                            ? Math.Max(MinimumBitrateMbps, BitrateMbps - 1)
                            : Math.Max(outageFloor, BitrateMbps - .5);
                        congestedWindows = 0;
                        backoffMs = 1000;
                    }
                    inOutage = true;
                    if (directHevc)
                    {
                        cautiousIncrease = true;
                        if (outageRemainingMs > 0) clusteredOutage = true;
                    }
                    outageRemainingMs = 3000;
                    stableWindows = 0;
                }
                // Keep early cuts at high rates. A single late burst
                // should not undo a small quality increase.
                bool urgent = stalled && (BitrateMbps >= 8 || stalledPictures >= 2);
                // A first cut can leave a whole second of cooldown while the
                // opening queue is still growing. Require distinct late ACKs
                // and overdue pictures before going straight to the 1080p floor.
                if (!tradeCadence && directHevc && !ReducedResolution && FramesPerSecond >= 50 &&
                    delivery.ReceiptNumber > 0 && delivery.ReceiptNumber <= 2 * fpsLimit &&
                    BitrateMbps is > FullSizeHevcFloorMbps and <= InternetStartupMbps &&
                    newReceipt && risingDelay >= 4 && extra >= 3 * RisingDelayMs &&
                    queued >= 4 && stalledPictures >= 2)
                {
                    BitrateMbps = FullSizeHevcFloorMbps;
                    backoffMs = 1000;
                    congestedWindows = stableWindows = 0;
                }
                else if (BitrateMbps > InternetBitrateMbps && backoffMs == 0 &&
                    (urgent || risingDelay >= 2 || (delivery.WaitedForRoom && queued >= 4 && stalled)))
                {
                    if (directHevc) recoveringHighRate = true;
                    BitrateMbps = Math.Max(InternetBitrateMbps, Math.Floor(BitrateMbps * .75));
                    backoffMs = 60 * period;
                    risingDelay = stableWindows = 0;
                }
                else if (!tradeCadence && directHevc && FramesPerSecond >= 50 && backoffMs == 0 &&
                    BitrateMbps is > 1.25 and <= InternetBitrateMbps && queued >= 3)
                {
                    // At low rates require three distinct delayed receipts or
                    // another growing queue shortly after a radio outage.
                    bool pressure = BitrateMbps > EmergencyBitrateMbps
                        ? !inOutage && (stalledPictures >= 2 || (newReceipt && risingDelay >= 2))
                        : stalled && ((newReceipt && risingDelay >= 3) ||
                            (outageRemainingMs > 0 && !inOutage && stalledPictures >= 3));
                    if (pressure)
                    {
                        // While the route is being established, a growing
                        // queue plus overdue motion is stronger evidence than
                        // a single slow decoder startup or a late receipt.
                        bool opening = delivery.ReceiptNumber != 0 && delivery.ReceiptNumber <= fpsLimit * 10 &&
                            stalledPictures >= 2 && BitrateMbps is > EmergencyBitrateMbps and <= InternetStartupMbps;
                        BitrateMbps = opening ? Math.Max(EmergencyBitrateMbps, BitrateMbps - .75)
                            : BitrateMbps - (BitrateMbps > 2.5 ? .5 : .25);
                        backoffMs = 1000;
                        // Give the new rate a full window before a further
                        // reduction or resize can use the same evidence.
                        congestedWindows = stableWindows = 0;
                        queueGrew = true;
                    }
                }
            }
            bool busyWriter = (delivery.WaitedForRoom && !flushing) || write >= period;
            if (busyWriter) blocked++;
            if (busyWriter || (tradeCadence && (stalled || (newReceipt && risingDelay >= 2))) ||
                (newReceipt && extra > 60 && (!delivery.DirectMedia || stalled || risingDelay > 0))) congested++;
            else if (!flushing && !stalled && delivery.ReceiptTime.HasValue && extra < 35 && write < period * 0.5)
            {
                clear++;
                if (newReceipt && delivery.ReceiptNumber != 0) clearReceipts++;
            }
            if (framesMeasured == 1)
            {
                scrollPictures = timelyScrollReceipts = 0;
                sourcePictures = sourceUpdates = 0;
                sourceSeconds = 0;
                windowWireBytes = 0;
                windowSeconds = 0;
            }
            windowBytes += delivery.PictureBytes;
            windowWireBytes += delivery.WireBytes;
            windowSeconds += delivery.SendInterval.TotalSeconds;
            bool cellular4K = directHevc && profile.Height == 2160 && FramesPerSecond == 120 &&
                !ReducedResolution && CanAdjustBitrate && BitrateMbps is >= InternetStartupMbps and <= Mobile4KMbps &&
                delivery.BaselineReceiptTime is { TotalMilliseconds: > 10 and <= 75 };
            double gap = delivery.SendInterval.TotalMilliseconds;
            if (!cellular4K || delivery.SharedPause || busyWriter || stalled || queueGrew ||
                delivery.PendingFrames > delivery.MobilePendingLimit || extra >= 50 || outageRemainingMs > 0 || backoffMs > 0)
            {
                ResetMobileDetail();
            }
            else
            {
                if (!delivery.Scrolling || gap is <= 0 or > 65 || !delivery.TimelyMobileFeedback)
                    scrollHeadroom = false;
                // Two quick updates are enough to revoke the extra allowance
                // on wake. Never learn a slow source from blocked sends.
                fastUpdates = gap < 20 || delivery.WindowsSurfaces > 1 ? fastUpdates + 1 : 0;
                if (fastUpdates >= 2)
                {
                    pictureFactor = 1;
                    detailPictures = 0;
                }
                if (gap >= 120)
                {
                    if (detailPictures > 0) detailPictures--;
                    if (detailPictures == 0 && delivery.WindowsSurfaces == 0) pictureFactor = 1;
                }
                if (gap is > 0 and <= 65 && delivery.WindowsSurfaces > 0)
                {
                    sourcePictures++;
                    sourceUpdates += delivery.WindowsSurfaces;
                    sourceSeconds += delivery.SendInterval.TotalSeconds;
                }
            }
            if (delivery.Scrolling && directHevc && fpsLimit == 120 && profile.Width > Session.MaximumWidth &&
                delivery.SendInterval.TotalMilliseconds is > 0 and <= 65 && !flushing && !stalled)
            {
                scrollPictures++;
                if (newReceipt && delivery.TimelyMobileFeedback) timelyScrollReceipts++;
            }
            if (framesMeasured < WindowSize) return;
            // A pause or an idle desktop must not look like cheap 1080p.
            // Price full-size motion at the last sustained delivery rate,
            // including parity, retransmissions and tagged relay copies.
            bool measured = delivery.DirectMedia && windowWireBytes > 0 &&
                windowSeconds * FramesPerSecond is >= 10.5 and <= 14.4;
            // An app painting at 30–60 Hz on a 120 Hz desktop can establish
            // recovery to 5 Mbps. Price the real traffic, never extrapolate
            // those pictures to 120 fps or count repair bytes as demand.
            bool scrolling = scrollPictures == WindowSize && windowSeconds > 14.4 / FramesPerSecond;
            double wireMbps = (measured || scrolling) ? windowWireBytes * 8e-6 / windowSeconds : 0;
            double scrollMbps = scrollPictures == WindowSize && (scrolling || measured)
                ? windowBytes * 8e-6 / windowSeconds : 0;
            if (measured)
            {
                double overhead = Math.Max(0, windowWireBytes - windowBytes) * 8e-6 / windowSeconds;
                overheadMbps = overheadMbps == 0 ? overhead : .75 * overheadMbps + .25 * overhead;
                if (!ReducedResolution && FramesPerSecond >= 50 && blocked <= 1 && clearReceipts >= 6)
                    fullSizeMbps = fullSizeMbps == 0 ? wireMbps : .75 * fullSizeMbps + .25 * wireMbps;
            }
            bool busy = windowBytes * 8 * FramesPerSecond >= BitrateMbps * 650_000 * WindowSize;
            // HEVC spends unevenly across a pan. Smooth the actual share of
            // the wire budget only while Windows is producing new pictures.
            double load = windowSeconds > 0 ? windowWireBytes * 8e-6 / (windowSeconds * BitrateMbps) : 0;
            if (cellular4K && sourcePictures >= 6 && blocked == 0 && !queueGrew)
                mobileLoad = mobileLoad == 0 ? load : .6 * mobileLoad + .4 * load;
            else mobileLoad = 0;
            bool normalOverhead = windowBytes > 0 && windowWireBytes >= windowBytes &&
                windowWireBytes <= windowBytes * 1.2 + (mobileLoad > 0 ? 100 * WindowSize : 0);
            bool withinMobileBudget = normalOverhead && (mobileLoad > 0 ? mobileLoad <= 1 && load <= 1.25 : load <= 1);
            bool measuredMobile = cellular4K && sourcePictures >= 6 && clearReceipts >= 7 &&
                blocked == 0 && !queueGrew && delivery.TimelyMobileFeedback &&
                outageRemainingMs == 0 && backoffMs == 0 && withinMobileBudget;
            // Virtual displays can publish several surfaces per encoded picture.
            // Price continuous swipes by actual wire use, including repairs.
            // Leave the full-cadence path alone and withdraw on overspend.
            bool hadHeadroom = scrollHeadroom;
            scrollHeadroom = measuredMobile && fastUpdates >= 2 && delivery.Scrolling &&
                sourcePictures >= 10 && scrollPictures >= 10 && timelyScrollReceipts >= 7 &&
                sourceSeconds >= .9 * windowSeconds && windowSeconds is >= .12 and <= .24 &&
                load > 0 && Math.Max(load, mobileLoad) <= (hadHeadroom ? .92 : .72);
            if (cellular4K)
            {
                // Reserve 20% for headers, parity and variation in frame size.
                // Count every WGC arrival, including coalesced surfaces. Quiet
                // gaps, recovery traffic and late ACKs cannot buy larger frames.
                if (measuredMobile && fastUpdates < 2)
                {
                    double factor = .8 * FramesPerSecond * sourceSeconds / sourceUpdates;
                    pictureFactor = Math.Clamp(Math.Floor(factor * 4) / 4, 1, 3);
                    // Use existing idle refreshes only. A pause at the end of
                    // this window must not restart the refinement budget.
                    if (scrollPictures >= 6 && gap <= 65 && delivery.WindowsSurfaces > 0)
                        detailPictures = 3;
                }
                else if (clearReceipts < 6 || !normalOverhead || mobileLoad > 1.6)
                {
                    pictureFactor = 1;
                    detailPictures = 0;
                }
                else if (sourcePictures < 4) pictureFactor = 1;
                else if (mobileLoad > 1)
                {
                    // Trim persistent overspend without repeatedly jumping
                    // between the full 120 fps budget and a 30 Hz allowance.
                    pictureFactor = Math.Max(1, Math.Floor(4 * pictureFactor / mobileLoad) / 4);
                }
            }
            // On a fast 4K desktop, late receipts can keep arriving without
            // blocking writes. Try fewer, more detailed pictures before 720p.
            if (tradeCadence && (blocked >= 3 || congested >= 6))
            {
                FramesPerSecond = FramesPerSecond > 60 ? 60 : 30;
                fullSizeMbps = overheadMbps = 0;
                congestedWindows = stableWindows = 0;
            }
            else if (blocked >= 3 || congested >= 6)
            {
                if (directHevc && BitrateMbps >= InternetBitrateMbps) recoveringHighRate = true;
                stableWindows = 0;
                congestedWindows++;
                // Require sustained pressure across windows. Exhaust the rate
                // budget first. Only persistent backpressure costs motion.
                int minimum = delivery.DirectMedia ? 1 : MinimumBitrateMbps;
                bool keepSize = delivery.DirectMedia && !ReducedResolution &&
                    fullSizeMbps is > 0 and <= EmergencyBitrateMbps;
                int pressureWindows = keepSize && BitrateMbps == MinimumBitrateMbps ? 3 : 2;
                // Give full-size HEVC a measurement at the lower rate before
                // incurring a resolution change and its new reference frame.
                bool resizeBudget = directHevc ? BitrateMbps < FullSizeHevcFloorMbps : BitrateMbps <= EmergencyBitrateMbps;
                if (CanAdjustBitrate && delivery.DirectMedia && !ReducedResolution && !keepSize &&
                    resizeBudget && congestedWindows >= pressureWindows)
                {
                    ReducedResolution = true;
                    fullSizeMbps = 0;
                }
                if (CanAdjustBitrate && BitrateMbps > minimum && congestedWindows >= pressureWindows)
                {
                    if (BitrateMbps > MinimumBitrateMbps)
                        BitrateMbps = Math.Max(MinimumBitrateMbps, Math.Floor(BitrateMbps * (congested >= 10 ? .5 : .75)));
                    else if (BitrateMbps > EmergencyBitrateMbps)
                    {
                        // Reducing dimensions can increase the encoder's output.
                        // Leave room for the observed transport cost at either size.
                        double budget = keepSize ? fullSizeMbps : EmergencyBitrateMbps;
                        BitrateMbps = Math.Max(minimum, Math.Round((budget - overheadMbps) * 4) / 4);
                    }
                    else
                        BitrateMbps = Math.Max(minimum, BitrateMbps - (blocked >= 6 || congested >= 10 ? .5 : .25));
                    congestedWindows = 0;
                }
                else if (blocked >= 2 && congestedWindows >= 3)
                {
                    FramesPerSecond = Math.Max(Math.Min(fpsLimit, onBackup ? 15 : 30), FramesPerSecond * 3 / 4);
                    congestedWindows = 0;
                }
            }
            else
            {
                congestedWindows = 0;
                // Below the normal range, restore quality only after fresh
                // receipts show the route has drained at the current cadence.
                bool capped4K = Adaptive4K120 && FramesPerSecond < fpsLimit;
                bool mobile60 = capped4K && FramesPerSecond == 60 &&
                    delivery.BaselineReceiptTime is { TotalMilliseconds: > 10 and <= 75 };
                bool restoring = delivery.DirectMedia && (ReducedResolution || BitrateMbps < MinimumBitrateMbps ||
                    (capped4K && FramesPerSecond >= 60 && BitrateMbps < (mobile60 ? 6 : InternetBitrateMbps)));
                bool drained = blocked <= (restoring ? 1 : 0) && clearReceipts >= 6 &&
                    delivery.BaselineReceiptTime is { } baseline && extra < 35 &&
                    delivery.PendingFrames <= Math.Ceiling(baseline.TotalMilliseconds / period) + (restoring ? 2 : 1);
                // Do not raise the rate while recovery traffic alone
                // pushes the stream materially over its current budget.
                bool starting = delivery.DirectMedia && BitrateMbps is >= InternetStartupMbps and < InternetBitrateMbps;
                // Recover from a cellular cut during sustained 4K swipes.
                // Require fresh feedback and price the actual scroll cadence,
                // including repairs. A short burst after a stall cannot qualify.
                bool withinBudget = wireMbps >= scrollMbps && wireMbps <= Math.Min(BitrateMbps, scrollMbps * 1.2);
                bool steadySwipe = FramesPerSecond == 120 && !ReducedResolution &&
                    scrollMbps >= .75 && windowSeconds <= WindowSize / 45.0 && withinBudget && drained &&
                    clear >= 10 && clearReceipts >= 8 && blocked == 0 && !queueGrew && !clusteredOutage &&
                    backoffMs == 0 && outageRemainingMs == 0;
                // A 4K swipe rarely consumes 65% of the full 120 fps budget.
                // Allow small probes up to the Internet ceiling only with
                // fresh low-delay acknowledgements throughout active motion.
                bool fastSwipe = steadySwipe && fastReceipts >= 8 && delivery.FastFeedback && !recoveringHighRate;
                // A sleeping desktop can supply only ~30 updates/s to a 120 fps
                // encoder. At 3 Mb/s that can consume a full picture budget
                // while using just 0.75 Mb/s. Check demand per picture, but
                // charge the actual wire bytes and time for the whole window.
                bool enoughMotion = measuredMobile
                    ? scrollPictures >= 6 && timelyScrollReceipts >= 6 && windowSeconds <= WindowSize / 15.0
                    : cellular4K
                    ? scrollPictures >= 8 && timelyScrollReceipts >= 7 && clear >= 9 && windowSeconds <= WindowSize / 17.0
                    : scrollPictures >= 10 && timelyScrollReceipts >= 8 && clear >= 10 && windowSeconds <= WindowSize / 20.0;
                bool mobileSwipe = FramesPerSecond == 120 && !ReducedResolution &&
                    BitrateMbps >= InternetStartupMbps && BitrateMbps < (measuredMobile ? Mobile4KMbps : MobileScrollMbps) &&
                    enoughMotion && (measuredMobile || windowSeconds > WindowSize / 45.0) && busy && withinMobileBudget &&
                    drained && blocked == 0 && !queueGrew && (!clusteredOutage || measuredMobile) &&
                    backoffMs == 0 && outageRemainingMs == 0;
                bool cleanSwipe = steadySwipe && BitrateMbps < InternetBitrateMbps;
                bool scrollProbe = cleanSwipe || (scrolling && scrollMbps >= 1 && withinBudget);
                bool canProbe = restoring ? drained : starting && FramesPerSecond == fpsLimit
                    ? drained && ((measured && (busy || wireMbps >= 1)) || scrollProbe)
                    : scrolling && FramesPerSecond == fpsLimit ? drained && scrollProbe && scrollMbps >= BitrateMbps * .65
                    : busy || FramesPerSecond < fpsLimit;
                if (fastSwipe || mobileSwipe) canProbe = true;
                if (cellular4K && pictureFactor > 1 && !mobileSwipe) canProbe = false;
                // Measure the larger pictures before also raising the wire target.
                if (scrollHeadroom && !hadHeadroom) canProbe = false;
                // After congestion at high rates, a large picture can look
                // busy even while its packets are still draining. Require
                // sustained delivery before probing above 5 Mb/s again.
                bool highRateProbe = directHevc && recoveringHighRate && !ReducedResolution &&
                    FramesPerSecond == fpsLimit && BitrateMbps >= InternetBitrateMbps;
                if (highRateProbe && !mobileSwipe && (!drained || !measured || wireMbps > BitrateMbps * 1.15))
                    canProbe = false;
                if (measured && overheadMbps > .2 * BitrateMbps && wireMbps > BitrateMbps)
                    canProbe = false;
                // Keep the lower cadence through a relay detour. Require
                // fresh, in-budget motion before restoring detail and then FPS.
                if (capped4K && (delivery.DirectMedia || returnMbps > 0))
                    canProbe &= delivery.DirectMedia && drained && blocked == 0 && !queueGrew &&
                        (measured || scrollPictures >= 6) && load is > 0 and <= 1 &&
                        backoffMs == 0 && outageRemainingMs == 0;
                // A pair of late, queued ACKs can drain before the last
                // sample. Rebuild confidence before the next HEVC rate probe.
                // After clustered stalls require two extra seconds of clear,
                // drained video at full cadence before probing a higher rate.
                bool settlingCluster = clusteredOutage && directHevc && !ReducedResolution &&
                    FramesPerSecond == fpsLimit && BitrateMbps >= outageFloor;
                // A post-cut hold also prevents a second fast cut.
                bool settlingCut = DeferHevcProbesDuringBackoff && directHevc && !ReducedResolution &&
                    backoffMs > 0 && BitrateMbps is >= EmergencyBitrateMbps and < InternetBitrateMbps;
                if (delivery.Codec == FrameCodec.Hevc420 && FramesPerSecond == fpsLimit &&
                    (queueGrew || settlingCut || (directHevc && outageRemainingMs > 0 && BitrateMbps >= outageFloor) ||
                     (settlingCluster && !drained)))
                    stableWindows = 0;
                else if (clear >= (restoring ? 8 : 9) && blocked <= 1 && canProbe) stableWindows++;
                else stableWindows = restoring && !settlingCluster ? Math.Max(0, stableWindows - 1) : 0;
                double windowDuration = measuredMobile ? Math.Clamp(windowSeconds, WindowSize / (double)fpsLimit, .4)
                    : WindowSize / (double)fpsLimit;
                int extraWindows = settlingCluster ? (int)Math.Ceiling(2 / windowDuration) : 0;
                if (capped4K && delivery.DirectMedia && !restoring)
                {
                    // At 60 fps rebuild per-picture detail, then require about
                    // another second of healthy delivery before doubling cadence.
                    if (mobile60 && !delivery.TimelyMobileFeedback) stableWindows = 0;
                    if (canProbe && stableWindows >= (mobile60 ? 6 : 3))
                    {
                        FramesPerSecond = FramesPerSecond < 60 ? 60 : fpsLimit;
                        stableWindows = 0;
                    }
                }
                else if (FramesPerSecond < fpsLimit && !(capped4K && restoring))
                {
                    if (delivery.DirectMedia ? stableWindows >= 1 && drained : stableWindows >= 2)
                    {
                        FramesPerSecond = Math.Min(fpsLimit, FramesPerSecond + (delivery.DirectMedia ? 10 : 15));
                        stableWindows = 0;
                    }
                }
                else if (CanAdjustBitrate && restoring && drained && stableWindows >= (cleanSwipe ? 2 : 4) + extraWindows &&
                    (outageRemainingMs == 0 || (BitrateMbps < outageFloor && backoffMs == 0)))
                {
                    // Restore HEVC at the proven rate. Avoid raising the
                    // target and sending a full-size keyframe together.
                    if (directHevc && ReducedResolution && BitrateMbps >= EmergencyBitrateMbps &&
                        measured && blocked == 0 && extra < RisingDelayMs)
                        ReducedResolution = false;
                    else
                    {
                        BitrateMbps += cautiousIncrease || BitrateMbps < EmergencyBitrateMbps ? .25 : .5;
                        cautiousIncrease = clusteredOutage = false;
                        if (BitrateMbps >= 4) ReducedResolution = false;
                    }
                    stableWindows = 0;
                }
                else if (CanAdjustBitrate && !ReducedResolution && outageRemainingMs == 0)
                {
                    // Keep the same clear-route climb from 3 to 5 Mb/s, with
                    // a smaller change while the first HEVC frames settle.
                    bool halfStep = starting && delivery.Codec == FrameCodec.Hevc420 && fpsLimit >= 50;
                    int probeWindows = mobileSwipe && measuredMobile && !settlingCluster
                        ? (BitrateMbps < MobileScrollMbps ? 2 : 3)
                        : highRateProbe ? 20 : fastSwipe || (cellular4K && mobileSwipe && starting) ? 2
                        : mobileSwipe ? 3 : !halfStep ? 10 : cleanSwipe ? 3 : 5;
                    if (stableWindows >= probeWindows + extraWindows)
                    {
                        double step = highRateProbe || (halfStep && !fastSwipe && !mobileSwipe) ? .5 : 1;
                        BitrateMbps = Math.Min(mobileSwipe && !measuredMobile ? MobileScrollMbps : Mobile4KMbps,
                            BitrateMbps + (cautiousIncrease ? step / 2 : step));
                        if (highRateProbe) recoveringHighRate = false;
                        cautiousIncrease = clusteredOutage = false;
                        stableWindows = 0;
                    }
                }
            }
            framesMeasured = congested = blocked = clear = clearReceipts = 0;
            windowBytes = 0;
            return;
        }
        bool wifi = delivery.DirectMedia && delivery.Codec == FrameCodec.Hevc420 && fpsLimit > 60;
        bool growing = wifi && delivery.LocalQueueGrowing;
        if (wifi && newReceipt && delivery.ReceiptNumber != 0 && !delivery.SharedPause &&
            delivery.SendInterval.TotalMilliseconds is > 0 and <= 40 && !growing)
            clearReceipts++;
        // Respond while the queue is building. A stale ACK alone cannot
        // trigger the cut. Start a fresh window so we don't charge it twice.
        if (!growing) localPressure = 0;
        else if (newReceipt || delivery.PendingFrames >= 4) localPressure++;
        if (localPressure >= 3 && localRecovery != 12 && CanAdjustBitrate && BitrateMbps > MinimumBitrateMbps)
        {
            BitrateMbps = Math.Max(MinimumBitrateMbps, Math.Floor(BitrateMbps * .8));
            localRecovery = 12;
            framesMeasured = congested = blocked = clear = clearReceipts = stableWindows = 0;
            localPressure = 0;
            return;
        }
        // A viewer may send its receipt only after decode. A high round trip
        // alone is not evidence that the sender cannot sustain the cadence.
        if (delivery.WaitedForRoom || write >= period || delivery.PendingFrames >= 9) blocked++;
        if (growing || delivery.WaitedForRoom || write >= period * 0.55 || delivery.PendingFrames >= 7 ||
            (receipt >= Math.Max(65, period * 2.6) && (!wifi || delivery.PendingFrames >= 2)))
            congested++;
        else if (write < period * (delivery.FastFeedback ? .5 : .20) && (delivery.PendingFrames is null or <= 4)
            && receipt < Math.Max(40, period * 1.8))
            clear++;

        if (framesMeasured < WindowSize) return;
        if (congested >= 4)
        {
            if (wifi && (delivery.WaitedForRoom || delivery.PendingFrames >= 4 || localPressure > 0 ||
                delivery.SharedPause || receipt >= 65)) localRecovery = 12;
            stableWindows = 0;
            bool exhausted = !CanAdjustBitrate || BitrateMbps <= MinimumBitrateMbps;
            congestedWindows = !preferMotion || (exhausted && blocked >= 4) ? congestedWindows + 1 : 0;
            if (delivery.Codec != FrameCodec.Jpeg && CanAdjustBitrate)
                BitrateMbps = Math.Max(MinimumBitrateMbps, Math.Floor(BitrateMbps * .75));
            if (delivery.Codec == FrameCodec.Jpeg)
                jpegQuality = Math.Max(42, JpegQuality - 7);
            if (congestedWindows >= 2 || (!preferMotion && delivery.Codec != FrameCodec.Jpeg && !CanAdjustBitrate))
            {
                FramesPerSecond = Math.Max(Math.Min(8, fpsLimit), FramesPerSecond * 4 / 5);
                if (preferMotion) congestedWindows = 0;
            }
        }
        else
        {
            congestedWindows = 0;
            bool healthy = clear >= 10 && (!wifi || clearReceipts >= 8);
            stableWindows = healthy ? stableWindows + 1 : 0;
            // Idle repeats and a clump of ACKs after a blackout do not prove
            // that Wi-Fi can carry a higher sustained rate.
            bool cautious = wifi && localRecovery > 0;
            if (cautious && healthy) localRecovery--;
            if (stableWindows >= (cautious ? 4 : fastReceipts >= 8 && blocked == 0 && delivery.FastFeedback ? 2 : 3))
            {
                if (FramesPerSecond < fpsLimit)
                    FramesPerSecond = Math.Min(fpsLimit, FramesPerSecond + 3);
                else if (delivery.Codec != FrameCodec.Jpeg && CanAdjustBitrate)
                    BitrateMbps = Math.Min(MaximumBitrateMbps, BitrateMbps + (cautious ? 1 : 3));
                else if (delivery.Codec == FrameCodec.Jpeg)
                    jpegQuality = Math.Min(jpegLimit, JpegQuality + 3);
                stableWindows = 0;
            }
        }
        framesMeasured = congested = blocked = clear = clearReceipts = 0;
    }
}
