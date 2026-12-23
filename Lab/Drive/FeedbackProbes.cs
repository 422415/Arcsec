namespace Arcsec;

// The last healthy ACK may be followed by a quiet return path while the
// phone still receives video. Send spaced successors from the current
// reference chain. A repeat or a selective receipt takes the repair path.
internal static class FeedbackProbes
{
    internal const int IntervalMs = 65;

    // The final low-rate probe can leave a 275 ms hole followed by
    // another wait for an ACK. Use up to two small successors first,
    // still inside the caller's byte cap and the nine-probe allowance.
    internal const int BridgeMs = 135;
    internal static bool BridgeAllowed(uint pending, int probes, double oldestMs, double feedbackMs, double mbps) =>
        mbps is >= 1 and <= 2 && pending is 10 or 11 && probes < 9 &&
        feedbackMs <= 100 && oldestMs + BridgeMs + 275 <= 800;

    // A paced burst can fill the small window before either ordinary probe.
    // Keep the short cadence in that case too, without extending the horizon
    // or spending more slots. Allowed has already checked the byte budget.
    internal static int DirectInterval(uint pending, int probes, double oldestMs, int worker)
    {
        // One more paced successor can still fit the same 300 ms horizon.
        // Leave the remaining slots on the slower cadence for long stalls.
        uint fastLimit = worker >= 102 ? 11u : 10u;
        // Charging the slow interval for a fast probe adds an extra wait
        // when the oldest outstanding picture is between 235 and 260 ms.
        const int shortMs = 40;
        int reserveMs = worker >= 103 ? shortMs : IntervalMs;
        if (pending > fastLimit || oldestMs + reserveMs > 300) return IntervalMs;
        bool shortWait = probes == 2 || (worker >= 100 && probes == 3) || (worker >= 101 && probes < 2);
        return shortWait ? shortMs : IntervalMs;
    }

    // The frame clock runs before WaitForRoom. Credit just that period.
    // The room timer already subtracts time since the wait began.
    internal static int Remaining(int interval, int fps, double elapsedMs) =>
        Math.Max(0, interval - Math.Clamp((int)elapsedMs, 0, 1000 / fps));

    // Schedule one final timer tick at the deadline, even for a sub-frame wait.
    internal static TimeSpan? Tick(TimeSpan due, TimeSpan cadence, TimeSpan deadline, bool precise) =>
        due < deadline ? due : precise && due - cadence < deadline ? deadline : null;

    // Count the ordinary probes too. Leave a repair batch and a refresh
    // slot in history and price the next picture against the stall budget.
    internal static bool Allowed(uint pending, int probes, double oldestMs, long withProbe, double mbps,
        bool useSpareSlots = false, uint frame = 0, bool elapsedBudget = false)
    {
        // A small starting group can hit nine probes with just 14 frames
        // outstanding. Use only the slots left after the repair reserve.
        if (!(mbps is >= 1 and <= VideoAdaptation.InternetBitrateMbps &&
              pending >= 5 && pending < DirectVideo.Window - DirectVideo.RepairWindow - 1 &&
              probes < (useSpareSlots ? 12 : 9) && oldestMs + IntervalMs <= 800)) return false;
        // The first 300 ms can fill the byte budget while there is still
        // room for paced successors. Count only elapsed time at the target
        // rate after that, without borrowing from the upcoming probe wait.
        double budgetMs = elapsedBudget ? Math.Clamp(oldestMs, 300, 450) : 300;
        long budget = (long)Math.Min(192 * 1024, Math.Max(64 * 1024, mbps * 125 * budgetMs));
        if (withProbe <= budget) return true;
        if (frame != 0) DriveReplay.Current.ByteStop(frame, (int)oldestMs, withProbe, budget);
        return false;
    }

    // Once the phone has acknowledged new relay video, bridge a short
    // feedback pause. Six frames at 3 Mbps can already occupy 37.5 KB.
    // Only spaced successors can use the reserve, up to 180 ms of video.
    internal const int RelayIntervalMs = 45;
    internal static bool RelayAllowed(uint pending, int probes, double oldestMs, long withProbe, double mbps,
        bool reserve = false) =>
        mbps is >= 1 and <= 5 && pending is >= 3 and < 10 && probes < 3 &&
        oldestMs + RelayIntervalMs <= 350 && withProbe <= Math.Min(reserve ? 60_000 : 36_000, mbps * 125 * 180);
}
