#include "../Native/CapturePacer.h"
#include <algorithm>
#include <cassert>

int main() {
    using namespace std::chrono_literals;
    const auto now = std::chrono::steady_clock::time_point{};
    // Ordinary motion, no press hint. Repeated pixels can occupy more than
    // one refresh. Take the first changed picture, then wait a full slot.
    CapturePacer duplicates(120);
    duplicates.Publish(1s, now, false);
    duplicates.Taken(now);
    for (int i = 1; i <= 6; ++i) {
        auto t = 1000000us * i / 240;
        duplicates.Publish(1s+t, now+t, i == 2 || i == 6);
        if (i == 1 || i == 5) {
            assert(duplicates.ReleaseTime() > now+t);
            continue;
        }
        assert(duplicates.ReleaseTime() <= now+t);
        duplicates.Taken(now+t);
        if (i == 2 || i == 3)
            assert(duplicates.CheckRepeat() && duplicates.RetryRepeat());
    }
    // Two captures per picture. Once two samples agree, take an early
    // response, then preserve the gap to the next picture.
    CapturePacer fast(120);
    fast.Publish(1s, now, false);
    fast.Taken(now);
    fast.Publish(1s+4167us, now+4ms, false);
    fast.Publish(1s+8333us, now+8ms, true);
    assert(fast.HoldForPress(10022000, now+8ms));
    fast.Publish(1s+12500us, now+12ms, true);
    fast.Taken(now+12ms);
    // If the two captures differed, the next picture can return to the
    // original phase. Do not send the two pictures only one tick apart.
    auto fastMotion = fast;
    fastMotion.Publish(1s+16667us, now+16ms, false);
    assert(fastMotion.AdvanceForPress(0, now+16ms));
    auto due = fastMotion.ReleaseTime();
    assert(due > now+19ms && due < now+20ms);
    fastMotion.Taken(due);
    assert(fastMotion.CheckRepeat());
    auto fastRepeat = fastMotion;
    assert(fastRepeat.RetryRepeat());
    fastRepeat.Publish(1s+20833us, now+21ms, false);
    assert(fastRepeat.ReleaseTime() <= now+21ms);
    for (int i = 5; i <= 12; ++i) {
        const auto t = 1000000us*i/240;
        fastMotion.Publish(1s+t, now+t, i%2 == 0);
        if (i%2) assert(fastMotion.ReleaseTime() > now+t);
        else {
            auto next = std::max(now+t, fastMotion.ReleaseTime());
            assert(next >= due+7ms && next < now+t+3ms);
            fastMotion.Taken(next);
            due = next;
        }
    }
    fast.RecoverCadence();
    fast.Publish(1s+16667us, now+16ms, false);
    assert(!fast.AdvanceForPress(-10066000, now+16ms));
    assert(fast.AdvanceForPress(10066000, now+16ms));
    assert(fast.ReleaseTime() > now+18ms && fast.ReleaseTime() < now+19ms);
    fast.Taken(now+19ms);
    fast.Publish(1s+20833us, now+21ms, false);
    assert(fast.ReleaseTime() > now+21ms);
    fast.Publish(1s+25ms, now+25ms, true);
    assert(fast.ReleaseTime() > now+25ms);
    fast.Publish(1s+29167us, now+29ms, true);
    assert(fast.ReleaseTime() <= now+29ms);
    assert(!fast.HoldForPress(10230000, now+29ms));
    CapturePacer pace(60);
    // A press after quiet can change the picture between two slots.
    // Keep the next scheduled slot and leave follow-up clicks on grid.
    CapturePacer firstPress(60);
    for (int i=0; i<=490; ++i) {
        auto t=1000000us*i/240;
        firstPress.Publish(1s+t,now+t,i%4!=1);
        if (i%4==0) firstPress.Taken(now+t);
    }
    const auto firstStamp = 30310000; // 10.67 ms before the half-slot
    assert(firstPress.AdvanceForPress(firstStamp,now+2042ms));
    firstPress.Taken(now+2042ms);
    firstPress.Publish(1s+2045833us,now+2046ms,false);
    assert(firstPress.ReleaseTime()>now+2046ms);
    firstPress.Publish(1s+2050ms,now+2050ms,true);
    assert(firstPress.ReleaseTime()<=now+2050ms);
    firstPress.Taken(now+2050ms);
    firstPress.Publish(1s+2054167us,now+2054ms,false);
    firstPress.Publish(1s+2058333us,now+2058ms,true);
    assert(!firstPress.AdvanceForPress(30480000,now+2058ms));
    // A button press starts a timing sample. A match against the last
    // picture permits a one-refresh shift. Without it the slot stays put.
    CapturePacer probe(60);
    probe.Publish(1s, now, false);
    probe.Taken(now);
    probe.Publish(1s+4167us, now+4ms, false);
    assert(!probe.AdvanceForPress(10002000, now+4ms));
    probe.Publish(1s+8333us, now+8ms, true);
    assert(probe.SampleFirst());
    probe.Publish(1s+12500us, now+12ms, true);
    probe.Publish(1s+16667us, now+17ms, true);
    probe.Taken(now+17ms, true);
    assert(probe.ComparePrior());
    auto noMatch = probe;
    probe.RecoverCadence();
    for (int i=5;i<=8;++i) {
        const auto t=1000000us*i/240;
        noMatch.Publish(1s+t, now+t, i!=5);
        probe.Publish(1s+t, now+t, i!=5);
    }
    assert(noMatch.ReleaseTime() <= now+34ms);
    assert(probe.ReleaseTime() > now+34ms);
    // The two halves of a continuously scrolling slot both changed.
    // An early response must still consume exactly one 60 Hz slot.
    noMatch.Taken(now+34ms);
    for (int i=9; i<=34; ++i) {
        const auto t = 1000000us*i/240;
        noMatch.Publish(1s+t, now+t, i%4!=1);
        noMatch.SampleFirst();
        if (i%4==0) noMatch.Taken(now+t,true);
    }
    assert(noMatch.AdvanceForPress(11310000,now+142ms));
    noMatch.Taken(now+142ms);
    for (int i=35; i<=44; ++i) {
        const auto t = 1000000us*i/240;
        noMatch.Publish(1s+t, now+t, i!=35 && i!=40);
        assert((noMatch.ReleaseTime()<=now+t) == (i==39 || i==44));
        if (i==39 || i==44) noMatch.Taken(now+t);
    }
    probe.Publish(1s+37500us, now+37ms, true);
    assert(probe.ReleaseTime() <= now+37ms);
    // Nearby refresh rates must keep the stream's own deadline.
    for (auto hz : {62, 220, 250}) for (auto fps : {60, 120}) {
        if (hz < fps) continue;
        CapturePacer fixed(fps);
        bool pending = false;
        int count = 0;
        for (int i = 0; i < hz; ++i) {
            auto t = 1000000us * i / hz;
            if (pending && fixed.ReleaseTime() <= now + t) {
                fixed.Taken(fixed.ReleaseTime());
                ++count;
                pending = false;
            }
            fixed.Publish(1s+t, now+t, pending);
            pending = fixed.ReleaseTime() > now+t;
            if (!pending) {
                fixed.Taken(now+t);
                ++count;
            }
        }
        assert(count == fps);
    }
    // Measured 240 Hz captures ran at 4.15 ms briefly. A fixed grid
    // exhausted its slack and started draining duplicates between slots.
    CapturePacer drift(120);
    for (int i = 0; i < 240; ++i) {
        auto t = i * 4150us;
        drift.Publish(1s + t, now + t, i != 0 && !(i % 2));
        if (i % 2) assert(drift.ReleaseTime() > now + t + 4150us);
        else {
            assert(drift.ReleaseTime() <= now + t);
            drift.Taken();
        }
    }
    pace.Publish(1s, now, false);
    assert(pace.ReleaseTime() <= now);

    // At 120 Hz the only remaining picture may be halfway to the next slot.
    // Its source clock is intentionally unrelated to the callback clock.
    pace.Publish(1s + 8333us, now + 8ms, false);
    const auto drain = pace.ReleaseTime();
    assert(drain > now + 17ms && drain < now + 22ms);
    pace.Publish(1s + 16667us, now + 17ms, true);
    assert(pace.ReleaseTime() <= now + 17ms);
    pace.Publish(1s + 25ms, now + 25ms, true);
    assert(pace.ReleaseTime() <= now + 25ms);

    // A new burst after idle starts immediately. Several intermediate
    // replacements on a 240 Hz desktop cannot extend the drain deadline.
    pace.Publish(2s, now + 1s, false);
    assert(pace.ReleaseTime() <= now + 1s);
    pace.Publish(2s + 4167us, now + 1004ms, false);
    const auto last = pace.ReleaseTime();
    pace.Publish(2s + 8333us, now + 1009ms, true);
    pace.Publish(2s + 12500us, now + 1013ms, true);
    assert(pace.ReleaseTime() == last && last > now + 1017ms && last < now + 1022ms);

    // After a half-slot notification, one picture per 60 Hz interval
    // must not inherit the initial 11 ms wait for the rest of the video.
    CapturePacer video(60);
    video.Publish(1s, now, false);
    video.Taken(now);
    video.Publish(1s + 8333us, now + 8333us, false);
    assert(video.ReleaseTime() > now + 16ms);
    video.Taken(video.ReleaseTime());
    for (int i = 1; i <= 9; ++i) {
        const auto at = 8333us + i*16667us;
        video.Publish(1s + at, now + at, false);
        if (i >= 7) assert(video.ReleaseTime() <= now + at);
        video.Taken(video.ReleaseTime() > now + at ? video.ReleaseTime() : now + at);
    }

    // A 60 fps movie can alternate 5 and 3 display refreshes. Once the
    // stream is established the short interval must not incur an 8 ms wait.
    CapturePacer movie(60);
    for (int i = 0; i <= 8; ++i) {
        const auto at = (4*i + i%2)*1000000us/240;
        movie.Publish(1s + at, now + at, false);
        if (i >= 4) assert(movie.ReleaseTime() <= now + at);
        movie.Taken(std::max(movie.ReleaseTime(), now + at));
    }

    // The compositor can deliver the old scroll position at tick three.
    // An exact repeat allows the new position at tick four to use that slot.
    CapturePacer scroll(60);
    scroll.Publish(1s, now, false);
    scroll.Taken(now);
    scroll.Publish(1s + 12500us, now + 12500us, false);
    scroll.Taken(scroll.ReleaseTime());
    assert(scroll.CheckRepeat() && scroll.RetryRepeat());
    scroll.Publish(1s + 16667us, now + 20ms, false);
    assert(scroll.ReleaseTime() <= now + 20ms);

    // A few adjacent callbacks during mixed-rate playback do not show
    // that the entire desktop has returned to a steady 240 Hz clock.
    CapturePacer mixed(60);
    for (int i = 0; i <= 120; ++i) {
        const auto at = 1000000us * i / 60;
        mixed.Publish(1s + at, now + at, false);
        mixed.Taken(now + at);
    }
    mixed.Publish(3s + 8333us, now + 2008333us, false);
    mixed.Publish(3s + 12500us, now + 2012500us, true);
    assert(!mixed.SampleFirst());

    // At 75 Hz an early frame may reach its timeout before the next callback.
    // The following update must wait for the next 60 Hz slot.
    CapturePacer slow(60);
    slow.Publish(1s, now, false);
    slow.Taken();
    slow.Publish(1s + 13333us, now + 13ms, false);
    assert(slow.ReleaseTime() > now + 13ms && slow.ReleaseTime() < now + 26ms);
    slow.Taken();
    slow.Publish(1s + 26667us, now + 26ms, false);
    assert(slow.ReleaseTime() > now + 32ms);

    // At 100 Hz a recent click must not drain the 20 ms callback just
    // before the normal 30 ms update, sending both less than 1 ms apart.
    CapturePacer hundred(60);
    hundred.Publish(1s, now, false);
    hundred.Taken(now);
    hundred.Publish(1s+10ms, now+10ms, false);
    assert(!hundred.AdvanceForPress(10000000, now+10ms));
    hundred.Taken(hundred.ReleaseTime());
    hundred.Publish(1s+20ms, now+20ms, false);
    assert(hundred.ReleaseTime() > now+30ms);

    // A wake key was followed by an unchanged surface and then fresh text
    // 8.33 ms later. Only that key may release a second picture early.
    CapturePacer wake(60);
    wake.Publish(1s, now, false);
    wake.Taken(now);
    wake.Publish(2s, now + 1s, false);
    wake.Taken(now + 1s);
    auto coalesced = wake;
    coalesced.Publish(2s + 8333us, now + 1001ms, false);
    assert(!coalesced.AdvanceForPress(-19950000, now + 1003ms));
    coalesced.Publish(2s + 12500us, now + 1009ms, true);
    assert(coalesced.AdvanceForPress(-19950000, now + 1009ms));
    wake.Publish(2s + 4167us, now + 1005ms, false);
    assert(!wake.AdvanceForPress(-19920000, now + 1005ms));
    wake.Publish(2s + 8333us, now + 1010ms, true);
    assert(!wake.AdvanceForPress(-18000000, now + 1010ms));
    assert(wake.AdvanceForPress(-19920000, now + 1010ms));
    assert(wake.ReleaseTime() <= now + 1010ms);
    wake.Taken(now + 1010ms);
    wake.Publish(2s + 12500us, now + 1014ms, false);
    assert(!wake.AdvanceForPress(-19920000, now + 1014ms));
    assert(wake.ReleaseTime() > now + 1023ms);

    // An idle callback 62.5 ms before the wake, then two notifications
    // together. The second replaced the first before the consumer ran.
    CapturePacer quiet(60);
    quiet.Publish(1s, now, false);
    quiet.Taken(now);
    quiet.Publish(1s + 62500us, now + 63ms, false);
    quiet.Publish(1s + 66667us, now + 63ms, true);
    quiet.Taken(now + 64ms);
    quiet.Publish(1s + 75ms, now + 71ms, false);
    assert(quiet.AdvanceForPress(-10620000, now + 71ms));
    assert(quiet.ReleaseTime() <= now + 71ms);

    // A due 240 Hz capture just after a press can trade one refresh for
    // the response. The first identical pair establishes one tick of margin.
    CapturePacer click(60);
    click.Publish(1s, now, false);
    click.Taken();
    click.Publish(1s + 12500us, now + 12ms, false);
    click.Publish(1s + 16667us, now + 17ms, true);
    assert(!click.HoldForPress(10000000, now + 17ms)); // stale press
    assert(!click.HoldForPress(10150000, now + 17ms)); // too recent
    auto idle = click;
    auto stalled = click;
    stalled.Taken();
    stalled.Publish(1s + 45833us, now + 46ms, false);
    assert(stalled.ReleaseTime() <= now + 46ms);
    stalled.Taken();
    stalled.Publish(1s + 50ms, now + 50ms, false);
    assert(stalled.ReleaseTime() > now + 60ms);
    stalled.Publish(1s + 58333us, now + 58ms, true);
    stalled.Publish(1s + 62500us, now + 62ms, true);
    assert(stalled.ReleaseTime() <= now + 62ms);
    assert(!stalled.HoldForPress(-10565000, now + 62ms));
    auto key = click;
    assert(key.HoldForPress(-10110000, now + 17ms));
    key.Publish(1s + 20833us, now + 21ms, true);
    assert(!key.HoldForPress(-10110000, now + 21ms));
    key.Taken();
    auto scrolling = key;
    scrolling.Publish(1s + 33333us, now + 33ms, false);
    scrolling.Publish(1s + 37500us, now + 37ms, true);
    assert(!scrolling.HoldForPress(-10310000, now + 37ms));
    auto sustained = scrolling;
    for (int i=1; i<=96; i++) {
        auto offset = 37500us + std::chrono::microseconds(i*16667);
        sustained.Taken();
        sustained.Publish(1s+offset-4167us, now+offset-4167us, false);
        sustained.Publish(1s+offset, now+offset, true);
        assert(!sustained.HoldForPress(-(10000000 + offset.count()*10 - 60000), now+offset));
    }
    assert(scrolling.HoldForPress(10310000, now + 37ms));
    key.RecoverCadence();
    key.Publish(1s + 25000us, now + 25ms, false);
    key.Publish(1s + 29167us, now + 29ms, true);
    key.Publish(1s + 33333us, now + 33ms, true);
    assert(!key.AdvanceForPress(-10110000, now + 33ms)); // held key is over a frame old
    assert(key.AdvanceForPress(-10210000, now + 33ms));  // a new key can still use the margin
    key = click;
    assert(key.HoldForPress(-9999000, now + 17ms)); // just past four refreshes
    key = click;
    assert(key.HoldForPress(-10020000, now + 17ms));
    key = click;
    assert(!key.HoldForPress(-10070000, now + 17ms));
    assert(click.HoldForPress(10110000, now + 17ms));
    assert(click.ReleaseTime() > now + 21ms && click.ReleaseTime() <= now + 24ms);
    click.Publish(1s + 20833us, now + 21ms, true);
    assert(click.ReleaseTime() <= now + 21ms);
    click.Taken();
    click.RecoverCadence();
    // Three actual 240 Hz notifications with timestamp jitter. A late
    // first one followed by a shorter interval didn't cost a refresh.
    auto jitter = click;
    jitter.Publish(1s + 25287us, now + 25ms, false);
    jitter.Publish(1s + 29289us, now + 29ms, true);
    jitter.Publish(1s + 33455us, now + 33ms, true);
    assert(jitter.AdvanceForPress(10200000, now + 33ms));
    click.Publish(1s + 25000us, now + 25ms, false);
    click.Publish(1s + 29167us, now + 29ms, true);
    click.Publish(1s + 33333us, now + 33ms, true);
    assert(click.ReleaseTime() > now + 33ms);
    auto early = click;
    auto missed = click;
    missed.Publish(1s + 37500us, now + 37ms, true);
    missed.Taken();
    missed.Publish(1s + 45833us, now + 46ms, false);
    missed.Publish(1s + 50000us, now + 50ms, true);
    assert(!missed.AdvanceForPress(10360000, now + 50ms));
    assert(!early.AdvanceForPress(10260000, now + 33ms));
    auto quarter = early;
    assert(!quarter.AdvanceForPress(10244000, now + 33ms)); // 8.93 ms
    assert(quarter.AdvanceForPress(10231000, now + 33ms));  // 10.23 ms
    assert(early.AdvanceForPress(10200000, now + 33ms));
    assert(early.Advanced());
    early.Taken();
    auto repeated = early;
    repeated.RecoverCadence();
    repeated.Publish(1s + 45833us, now + 46ms, false);
    repeated.Publish(1s + 50000us, now + 50ms, true);
    assert(!repeated.AdvanceForPress(10360000, now + 50ms));
    early.Publish(1s + 37498us, now + 37ms, false); // just before the consumed slot
    assert(early.ReleaseTime() > now + 37ms);
    early.Publish(1s + 54167us, now + 54ms, true);
    assert(early.ReleaseTime() <= now + 54ms);
    click.Publish(1s + 37500us, now + 37ms, true);
    assert(click.HoldForPress(10310000, now + 37ms));
    click.Publish(1s + 41667us, now + 42ms, true);
    click.Taken();
    auto twice = click;
    twice.RecoverCadence();
    twice.Publish(1s + 45833us, now + 46ms, false);
    twice.Publish(1s + 50000us, now + 50ms, true);
    // Sub-millisecond corrections on a 240 Hz clock can spread over
    // several timestamps. A missing tick must still discard the margin.
    for (bool gap : {false, true}) {
        auto rolling = twice;
        for (int i=13; i<=32; ++i) {
            if (gap && i==31) continue;
            auto t = 1000000us * i / 240;
            if (i==28) t += 590us;
            if (i==31) t += 160us;
            if (i==32) t += 377us;
            rolling.Publish(1s+t, now+t, i%4!=3);
            if (i%4==2) rolling.Taken(now+t);
        }
        assert(rolling.AdvanceForPress(11233000, now+133ms) == !gap);
    }
    auto boundary = twice;
    boundary.Publish(1s + 54167us, now + 54ms, true);
    boundary.Publish(1s + 58333us, now + 58ms, true);
    // A press 3.8 ms before this slot missed its first replacement.
    // Preserve the hint for the response two refreshes later.
    assert(!boundary.HoldForPress(10545000, now + 58ms));
    boundary.Taken(now + 58ms);
    boundary.Publish(1s + 62500us, now + 62ms, false);
    boundary.Publish(1s + 66667us, now + 66ms, true);
    assert(boundary.AdvanceForPress(10545000, now + 66ms));
    boundary.Taken(now + 66ms);
    for (int i=17; i<=26; ++i) {
        const auto stamp = 1s + 1000000us*i/240;
        boundary.Publish(stamp, now+(stamp-1s), i!=17 && i!=22);
        assert((boundary.ReleaseTime() <= now+(stamp-1s)) == (i==21 || i==26));
        if (i==21 || i==26) boundary.Taken(now+(stamp-1s));
    }
    auto typed = twice;
    assert(!typed.AdvanceForPress(-10400000, now + 50ms)); // 10 ms, too soon
    assert(typed.AdvanceForPress(-10390000, now + 50ms));  // 11 ms, two confirmed repeats
    typed.Taken(now + 50ms);
    auto duplicate = typed;
    assert(duplicate.RetryRepeat());
    duplicate.Publish(1s + 54167us, now + 54ms, false);
    assert(duplicate.ReleaseTime() > now + 54ms);
    duplicate.Publish(1s + 58333us, now + 58ms, true);
    assert(duplicate.ReleaseTime() <= now + 58ms);
    typed.Publish(1s + 54167us, now + 54ms, false);
    typed.Publish(1s + 58333us, now + 58ms, true);
    assert(typed.ReleaseTime() > now + 58ms); // do not spend the same slot twice
    assert(twice.AdvanceForPress(10390000, now + 50ms));
    twice.Taken(now + 50ms);
    twice.Publish(1s + 54167us, now + 54ms, false);
    twice.Publish(1s + 58333us, now + 58ms, true);
    assert(twice.ReleaseTime() > now + 58ms);
    twice.Publish(1s + 70833us, now + 71ms, true);
    assert(twice.ReleaseTime() <= now + 71ms);
    click.Publish(1s + 45833us, now + 46ms, false);
    click.Publish(1s + 50000us, now + 50ms, true);
    auto changed = click;
    click.RecoverCadence();
    click.Publish(1s + 54167us, now + 54ms, true);
    assert(click.ReleaseTime() <= now + 54ms);
    // Different pixels, or no GPU result, preserve the shifted deadline.
    changed.Publish(1s + 54167us, now + 54ms, true);
    assert(changed.ReleaseTime() > now + 54ms);
    auto justInTime = changed;
    justInTime.RecoverCadence();
    assert(justInTime.ReleaseTime() <= now + 54ms);
    justInTime.Taken();
    justInTime.Publish(1s + 58333us, now + 58ms, false);
    assert(justInTime.ReleaseTime() > now + 58ms);
    changed.Publish(1s + 58333us, now + 58ms, true);
    assert(!changed.CanRecover()); // The shifted slot has already arrived.
    assert(changed.ReleaseTime() <= now + 58ms);

    // No replacement arrived. Draining the held picture must not cost
    // another slot, and a slower desktop must not hold its due picture.
    assert(idle.HoldForPress(10110000, now + 17ms));
    assert(!idle.HoldForPress(10110000, idle.ReleaseTime()));
    idle.Taken();
    idle.Publish(1s + 33333us, now + 34ms, false);
    assert(idle.ReleaseTime() <= now + 34ms);
    assert(!idle.HoldForPress(10280000, now + 34ms));

    // Four equal refreshes across a slot leave room to move one earlier.
    CapturePacer span(60);
    span.Publish(1s, now, false);
    span.Taken(now);
    span.Publish(1s + 4167us, now+4ms, false);
    assert(span.SampleFirst());
    for (int k = 2; k <= 4; ++k)
        span.Publish(1s + k*4167us, now + k*4167us, true);
    auto suppressed = span;
    suppressed.Taken(now+17ms);
    assert(!suppressed.CanRecover());
    span.Taken(now+17ms, true);
    assert(span.CanRecover());
    auto moving = span;
    span.Publish(1s+20833us, now+21ms, false);
    span.RecoverCadence();
    span.Publish(1s+25000us, now+25ms, true);
    span.Publish(1s+29167us, now+29ms, true);
    assert(span.ReleaseTime() <= now+29ms);
    span.Taken(now+29ms);
    // A source can repeat one refresh without missing a WGC notification.
    // After rechecking two ticks, only the matching result permits an advance.
    for (int k = 8; k <= 247; k++) {
        const auto t = k * 12500us / 3;
        span.Publish(1s+t, now+t, k%4!=0);
        if (k==245) assert(span.SampleFirst());
        if (k%4==3) span.Taken(now+t, k==247);
    }
    auto slipped = span;
    span.RecoverCadence();
    for (auto* p : {&span, &slipped}) {
        for (int k = 248; k <= 253; ++k) {
            const auto t = k * 12500us / 3;
            p->Publish(1s+t, now+t, k%4!=0);
            if (k%4==3) p->Taken(now+t);
        }
    }
    assert(span.AdvanceForPress(20430000, now+1054ms));
    assert(!slipped.AdvanceForPress(20430000, now+1054ms));
    moving.Publish(1s+29167us, now+29ms, false);
    assert(moving.ReleaseTime() > now+29ms);
    moving.Publish(1s+33333us, now+33ms, true);
    assert(!moving.CanRecover());

    // The 60 fps stream should take every fourth regular capture, even
    // with a 4.15 ms display clock. After two quiet seconds sample the
    // adjacent capture. A match can move one tick, a miss stays on grid.
    CapturePacer motion(60);
    for (int i = 0; i <= 488; ++i) {
        auto t = i * 4150us;
        motion.Publish(1s + t, now + t, i && i%4 != 1);
        if (i == 487) assert(motion.SampleFirst());
        if (i%4 != 0) assert(motion.ReleaseTime() > now+t);
        else {
            assert(motion.ReleaseTime() <= now+t);
            motion.Taken(now+t, i==488);
        }
    }
    auto steady = motion;
    motion.RecoverCadence();
    for (auto* p : { &steady, &motion }) {
        for (int i=489; i<=491; ++i) {
            auto t = i * 4150us;
            p->Publish(1s+t, now+t, i!=489);
        }
    }
    assert(motion.ReleaseTime() <= now+491*4150us);
    assert(steady.ReleaseTime() > now+491*4150us);

    // A late callback after stable 240 Hz delivery must beat the
    // fallback timer. No callback at all still drains the final update.
    CapturePacer late(60);
    for (int i=0; i<=16; ++i) {
        auto t = i * 4167us;
        late.Publish(1s+t, now+t, i%4!=1);
        if (i%4==0) late.Taken(now+t);
    }
    auto skipped = late;
    auto base = now + 16*4167us;
    late.Publish(1s+17*4167us, base+4500us, false);
    late.Publish(1s+18*4167us, base+8500us, true);
    late.Publish(1s+19*4167us, base+12500us, true);
    auto timeout = late.ReleaseTime();
    assert(timeout > base+23700us && timeout < base+26ms);
    late.Publish(1s+21*4167us, base+23700us, true);
    assert(late.ReleaseTime() <= base+23700us);

    // Motion stops one refresh into a slot. Deliver the last update
    // after two quiet refreshes, even if a replacement races the timer.
    auto quietEnd = skipped;
    quietEnd.Publish(1s+17*4167us, base+4200us, false);
    const auto quietDeadline = quietEnd.ReleaseTime();
    assert(quietDeadline > base+12500us && quietDeadline < base+15ms);
    auto pairEnd = quietEnd;
    pairEnd.Publish(1s+18*4167us, base+8350us, true);
    assert(pairEnd.ReleaseTime() > base+20ms && pairEnd.ReleaseTime() < base+22ms);
    quietEnd.Publish(1s+18*4167us, quietDeadline+100us, true);
    assert(quietEnd.ReleaseTime() <= quietDeadline);

    // After a pause the input hint can arrive during the pending slot.
    // Re-evaluating the hint must not start the quiet interval over.
    CapturePacer sparsePress(60);
    sparsePress.Publish(1s, now, false);
    sparsePress.Taken(now);
    sparsePress.Publish(1s+4167us, now+4ms, false);
    assert(sparsePress.ReleaseTime() > now+18ms);
    assert(!sparsePress.AdvanceForPress(10001000,now+6ms));
    assert(sparsePress.ReleaseTime() < now+14ms);
    sparsePress.Taken(sparsePress.ReleaseTime());
    sparsePress.Publish(1s+16667us, now+17ms, false);
    assert(sparsePress.ReleaseTime() > now+17ms);

    // A doubled source interval can reach the slot three milliseconds
    // early. A second callback with the same timestamp is still early.
    skipped.Publish(1s+17*4167us, base+4800us, false);
    skipped.Publish(1s+18*4167us, base+12400us, true);
    auto end = skipped.ReleaseTime();
    skipped.Publish(1s+20*4167us, base+13500us, true);
    skipped.Publish(1s+20*4167us+1us, base+16200us, true);
    assert(skipped.ReleaseTime() == end && end > base+21ms);
    skipped.Publish(1s+21*4167us, base+21ms, true);
    assert(skipped.ReleaseTime() <= base+21ms);

    // A confirmed repeated picture amid motion can yield to the next
    // refresh. Regular 30 fps video must not keep shifting the grid.
    for (const int gap : {2, 10}) {
        CapturePacer p(60);
        for (int i = 0; i <= 4*gap + 6; ++i) {
            const auto t = i * 4167us;
            p.Publish(1s+t, now+t, i && (i <= 5 ? i%4 != 1 : i%4 != 2));
            if (i == 0 || i == 4 || (i >= 5 && i%4 == 1)) {
                assert(p.ReleaseTime() <= now+t);
                p.Taken(now+t);
                if (i == 4) {
                    assert(p.RetryRepeat());
                    auto gapTest = p;
                    gapTest.Publish(1s + 5*4167us, now + 21ms, false);
                    gapTest.Taken(now + 21ms);
                    gapTest.Publish(1s + 14*4167us, now + 58ms, false);
                    assert(gapTest.ReleaseTime() <= now + 58ms);
                    gapTest.Taken(now + 58ms);
                    gapTest.Publish(1s + 15*4167us, now + 62ms, false);
                    assert(gapTest.ReleaseTime() > now + 62ms);
                    gapTest.Publish(1s + 17*4167us, now + 71ms, true);
                    assert(gapTest.ReleaseTime() <= now + 71ms);
                    gapTest.Taken(now + 71ms);
                    gapTest.Publish(1s + 18*4167us, now + 75ms, false);
                    assert(gapTest.ReleaseTime() > now + 75ms);
                }
                if (i == 4*gap + 5) assert(p.RetryRepeat() == (gap==10));
            } else if (i == 4*gap + 6) assert((p.ReleaseTime() <= now+t) == (gap==10));
        }
    }
    // A repeat immediately before a seven-refresh WGC gap is unrelated
    // to a repeat of the first picture after the gap.
    CapturePacer interrupted(60);
    auto arrive = [&](int i) {
        auto t = i * 4167us;
        interrupted.Publish(1s+t, now+t, false);
        assert(interrupted.ReleaseTime() <= now+t);
        interrupted.Taken(now+t);
    };
    arrive(0);
    for (int i=1; i<4; ++i) interrupted.Publish(1s + i*4167us, now + i*4167us, i>1);
    arrive(4);
    assert(interrupted.RetryRepeat());
    arrive(11);
    // WGC repeated a picture after a gap, then delivered two new
    // pictures two ticks apart. The second lasted only one tick.
    auto frozen = interrupted;
    assert(frozen.RetryRepeat());
    frozen.Publish(1s + 13*4167us, now + 54ms, false);
    assert(frozen.ReleaseTime() <= now + 54ms);
    frozen.Taken(now + 54ms);
    frozen.Publish(1s + 14*4167us, now + 58ms, false);
    assert(frozen.ReleaseTime() > now + 58ms);
    frozen.Publish(1s + 15*4167us, now + 63ms, true);
    assert(frozen.ReleaseTime() <= now + 63ms);
    interrupted.Publish(1s + 12*4167us, now + 50ms, false);
    arrive(13);
    assert(interrupted.RetryRepeat());
    arrive(14);
    for (int i=15; i<18; ++i) interrupted.Publish(1s + i*4167us, now + i*4167us, i>15);
    arrive(18);
    assert(interrupted.RetryRepeat()); // replacement was held five refreshes
    arrive(19);
    assert(!interrupted.RetryRepeat()); // never retry the same slot indefinitely

    // Four desktop refreshes per movie picture, with unrelated scrolling
    // on every refresh. Clicks can shift a capture but must not skip a film
    // picture or show one twice. Try every start offset on the 240 Hz clock.
    for (int phase = 0; phase < 4; ++phase) {
        CapturePacer film(60);
        film.TrackVideo(true);
        int last = -1, held = -1;
        int64_t pressed = 0;
        bool replacing = false, same = false, early = false, delayed = false;
        auto picture = [phase](int tick) { return (tick + phase) / 4; };
        for (int i = 0; i < 480; ++i) {
            auto t = std::chrono::microseconds((i * 1000000LL + 120) / 240);
            film.Publish(1s + t, now + t, replacing);
            if (same && film.CanRecover()) film.RecoverCadence();
            same = false;
            if (i >= 60 && i % 41 == 0) pressed = 10000000 + 10*t.count() - 16000;
            bool advanced = film.AdvanceForPress(pressed, now + t);
            if (advanced) {
                early = true;
                pressed = 0;
            }
            replacing = true;
            if (!advanced && film.ReleaseTime() <= now + t && film.HoldForPress(pressed, now + t)) {
                delayed = true;
                pressed = 0;
                held = i;
                continue;
            }
            if (!advanced && film.SampleFirst()) held = i;
            if (film.ReleaseTime() > now + t) continue;
            film.Taken(now + t, held >= 0);
            if (held >= 0) same = picture(held) == picture(film.ComparePrior() ? last : i);
            if (last >= 0) assert(picture(i) == picture(last) + 1);
            last = i;
            held = -1;
            replacing = false;
        }
        assert(early && delayed);
    }
}
