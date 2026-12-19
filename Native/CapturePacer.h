#pragma once
#include <chrono>
#include <cstdint>

// The caller owns one replaceable WGC surface and serializes Publish and Take.
// Keep the slot grid on the source clock. WGC timestamps can be ahead of QPC.
class CapturePacer {
    using Clock = std::chrono::steady_clock;
    using Stamp = std::chrono::duration<int64_t, std::ratio<1, 10000000>>;
    Stamp period{}, next{}, latest{}, spacing{};
    Stamp originalDeadline{}, typingUntil{}, resumed{};
    Stamp nextCheck{}, start{}, motionAfter{};
    Stamp lastRepeat{}, steadyUntil{}, pressDeadline{};
    unsigned checking = 0, shifts = 0, recoverySlots = 0;
    unsigned slots = 4;
    unsigned margin = 0;
    bool holding = false, mouseHold = false, advanced = false, rejoin = false;
    bool returnMouseTick = false;
    Stamp mouseUntil{}, probeAfter{}, firstMouse{};
    Stamp movingUntil{}, lastEarly{};
    bool probePrior = false, priorChanged = false;
    static constexpr unsigned Window = 16;
    Stamp recent[Window]{};
    Stamp streamDrift{};
    unsigned samples = 0, streamIntervals = 0;
    bool stableClock = false, trackVideo = false;
    enum class Probe { Prior, Current, Earlier, Aligned };
    Probe probe{};
    Clock::time_point release = Clock::time_point::min();
    Clock::time_point quiet = Clock::time_point::max();
    Clock::time_point takenAt = Clock::time_point::min();

    bool RegularCapture() const {
        const auto tick = period / slots;
        // Only follow the capture clock near an integer refresh ratio.
        // A 220 Hz source on a four-tick grid would deliver just 55 fps.
        // Allow 0.5% skew for the observed 4.15 ms nominal 240 Hz clock.
        return (spacing >= tick - tick / 200 && spacing <= tick + tick / 200) ||
            (stableClock && latest < mouseUntil);
    }

public:
    explicit CapturePacer(unsigned fps = 0)
        : period(fps ? (10000000 + fps / 2) / fps : 0), slots(fps == 120 ? 2 : 4) {}

    void Publish(Stamp source, Clock::time_point now, bool replacing) {
        if (period == Stamp::zero()) return;
        // Do not rearm a timeout that expired just before replacement.
        if (replacing && now >= ReleaseTime()) release = ReleaseTime();
        quiet = Clock::time_point::max();
        const auto slack = period * 15 / 100;
        spacing = source - latest;
        latest = source;
        // WGC may report 4.0 and 4.5 ms steps on a steady 240 Hz output.
        // Measure four complete video periods to tolerate clock jitter.
        // A missing or doubled step invalidates the entire window.
        if (period == Stamp(166667)) {
            const auto tick = period / slots;
            const auto span = tick * Window;
            // With one callback per movie frame, 60 fps on a 240 Hz desktop
            // can take 3, 4 or 5 refreshes. Bound the accumulated error too,
            // so a faster source cannot keep advancing the stream clock.
            const auto delta = std::chrono::abs(spacing - period);
            const auto drift = streamDrift + (spacing - period);
            const bool onGrid = delta <= period/200 || std::chrono::abs(delta - tick) <= period/200;
            if (replacing || !onGrid || std::chrono::abs(drift) > tick + tick/8) {
                streamIntervals = 0;
                streamDrift = {};
            } else {
                streamDrift = drift;
                if (streamIntervals < slots) ++streamIntervals;
                if (streamIntervals == slots && source + slack < next && !CanRecover())
                    next = source;
            }
            // On a steady 240 Hz desktop a coalesced callback can claim
            // two ticks and reach the slot early, then repeat its timestamp.
            // Give the next refresh a chance without moving the drain timer.
            if (stableClock && replacing && !holding && release > now && now < takenAt + period &&
                spacing >= 2*tick - tick/8 && spacing <= 2*tick + tick/8 &&
                source >= next - tick/8 && source <= next + tick/8)
                next += tick;
            if (spacing < tick - tick/4 || spacing > tick + tick/4) samples = 0;
            auto& oldest = recent[samples % Window];
            stableClock = samples >= Window && source - oldest >= span - tick/8 &&
                source - oldest <= span + tick/8;
            oldest = source;
            ++samples;
        }
        if (!RegularCapture()) {
            returnMouseTick = false;
            // A timestamp correction need not mean a lost capture. Discard
            // the repeat margin only when this is no longer one refresh.
            const auto tick = period / slots;
            if (spacing < tick / 2 || spacing >= tick * 3 / 2) margin = 0;
            start = Stamp::zero();
            shifts = 0;
        }
        const bool replacingHold = holding;
        holding = false;
        // After taking a slot early the following callback can land just
        // before the consumed deadline. Keep normal timestamp jitter on-grid.
        const bool stalled = spacing > period + slack;
        rejoin = stalled && spacing <= 3 * period && source < steadyUntil;
        if (next == Stamp::zero() || stalled || spacing < Stamp::zero() ||
            source + slack < next - period || source > next + 3 * period) {
            recoverySlots = 0;
            checking = 0;
            nextCheck = Stamp::zero();
            // The first few callbacks after a stall can still contain the
            // recovery image. Let it retry even if the old slot just did.
            lastRepeat = Stamp::zero();
            if (!rejoin) steadyUntil = Stamp::zero();
            motionAfter = source + std::chrono::seconds(2);
            margin = 0;
            advanced = false;
            mouseUntil = probeAfter = movingUntil = Stamp::zero();
            probePrior = priorChanged = false;
            originalDeadline = Stamp::zero();
            probe = Probe::Prior;
            // Resume on the first returning surface. A stale deadline can
            // sample a short update twice and skip its successor.
            typingUntil = stalled && next != Stamp::zero() && spacing <= 3 * period
                ? source + std::chrono::seconds(1) : Stamp::zero();
            // Match the viewer's 60 ms settling interval. A duplicate WGC
            // notification can arrive shortly before the key wakes the app.
            resumed = next != Stamp::zero() && spacing >= std::chrono::milliseconds(60)
                ? source : Stamp::zero();
            if (rejoin) {
                // A short WGC interruption can resume between pictures.
                // Send immediately, then rejoin the measured phase without
                // sending a second picture less than half a slot later.
                while (next + slack < source + period / 2) next += period;
            } else next = source + period;
        } else if (source + slack >= next) {
            const bool restore = advanced && returnMouseTick && source <= next + slack;
            returnMouseTick = false;
            if (trackVideo && checking) {
                // A failed third probe after two matching ticks places the
                // current slot immediately before the last copy.
                if (checking == 3 && probe == Probe::Earlier) {
                    probe = Probe::Aligned;
                    margin = 2;
                } else if (checking == 2) {
                    probe = probePrior ? Probe::Current : Probe::Prior;
                }
                checking = 0;
            }
            if (checking) {
                shifts = 0;
                // RecoverCadence clears a matching sample. If the middle of
                // the slot differed from both ends on successive probes,
                // a moving desktop can respond before the next 60 Hz slot.
                if (checking == 2 && latest < mouseUntil) {
                    if (!probePrior && priorChanged) movingUntil = latest + std::chrono::seconds(1);
                    priorChanged = probePrior;
                }
            }
            checking = 0;
            if (originalDeadline != Stamp::zero()) margin = 0;
            advanced = false;
            originalDeadline = Stamp::zero();
            // Stop a small difference between the display clock and the
            // nominal stream rate accumulating into a full refresh of drift.
            if (RegularCapture()) next = source + period;
            else do { next += period; } while (source + slack >= next);
            // Return a two-refresh advance over the next two slots.
            // This keeps the next click from inheriting an earlier phase.
            if (restore) {
                next += period / slots;
                if (margin) margin = 2;
            }
        } else if (replacingHold) {
            if (trackVideo) {
                // Keep the original deadline on the following movie picture.
                release = Clock::time_point::min();
                return;
            }
            nextCheck = Stamp::zero();
            // If a new picture has arrived, keep its phase to avoid sampling
            // it twice. Only recover the old grid on evidence of a repeat.
            originalDeadline = next;
            next = source + period;
        } else {
            // Give the next on-time callback a chance to supersede this one.
            // The first early update sets the absolute deadline for the slot.
            if (!replacing) {
                auto remaining = next - source;
                if (slots == 2 && RegularCapture() && remaining < period / 2) remaining = period / 2;
                // Only the fallback timer gets extra slack. A due
                // callback still releases immediately. At 240 Hz allow
                // two ticks for a delayed callback before draining a
                // stale intermediate picture as the next 60 fps slot.
                release = now + remaining + (stableClock ? period / 2 : slack);
            }
            // A burst can end between slots. Allow two 240 Hz refreshes
            // plus jitter for a successor. Once a replacement arrives,
            // keep the normal guard unless it still costs a whole period.
            // A slower desktop can still be on pace after this much
            // silence. Do not drain just before its next regular update.
            const auto silence = period * 9 / 16;
            if (period == Stamp(166667) && spacing > Stamp::zero() && spacing < silence &&
                (!replacing || now + period <= release))
                quiet = now + (replacing ? period * 3 / 4 : silence);
            return;
        }
        release = Clock::time_point::min();
    }

    Clock::time_point ReleaseTime() const {
        // Return half a slot over four intervals. At 120 fps this gives
        // the viewer at least 7.29 ms between pictures during recovery.
        if (recoverySlots && release < takenAt + period * 7 / 8)
            return takenAt + period * 7 / 8;
        return (stableClock || latest < mouseUntil) && quiet < release ? quiet : release;
    }

    bool CheckRepeat() const {
        // A 120 fps slot can land on the second copy of a 240 Hz surface.
        // A new timestamp alone doesn't tell us whether its pixels changed.
        if (slots == 2) return true;
        // A scrolling compositor can also repeat one refresh before
        // the next picture. Only an exact pixel match permits a retry.
        const auto tick = period / slots;
        const bool early = spacing >= 3*tick - tick/8 && spacing <= 3*tick + tick/8;
        return period == Stamp(166667) && (RegularCapture() || rejoin || early) && (advanced || !CanRecover());
    }

    // One capture at the edge of a long animation frame can be identical
    // to the last one we sent. When this happens during motion, spend the
    // slot on the following refresh instead. Verify all pixels first.
    bool RetryRepeat() {
        if (!CheckRepeat()) return false;
        if (advanced) {
            recoverySlots = 0;
            next = pressDeadline;
            advanced = false;
            margin = 0;
            return true;
        }
        if (slots == 2) {
            // No picture was submitted. Let the next refresh use this slot.
            // A changed replacement resumes the normal two-refresh spacing.
            next = latest + period / slots;
            return true;
        }
        const auto previous = lastRepeat;
        lastRepeat = latest;
        const auto elapsed = latest - previous;
        // A retry can land on a new picture which itself spans five
        // refreshes. If the very next regular slot repeats it, allow
        // another retry. Consecutive identical callbacks and regularly
        // repeated lower-rate content must not keep shifting the grid.
        const bool nextSlot = elapsed > period + period/8 && elapsed < period + 3*period/8;
        if (previous.count() && elapsed < 4 * period - period/8 && !nextSlot) return false;
        margin = 0;
        // Charge a non-regular replacement to the stale picture's
        // slot. The next callback may be two refreshes away.
        next = rejoin ? latest : latest + period/4;
        // A second correction in the same moving scene is stronger
        // evidence than a single duplicate. A short gap clears the
        // cooldown, but preserves this observation. Idle resets both.
        steadyUntil = latest + (latest < steadyUntil ? std::chrono::minutes(1) : std::chrono::seconds(2));
        return true;
    }

    bool Advanced() const { return advanced; }
    bool ComparePrior() const { return checking == 2 && probePrior; }
    bool CanRecover() const { return checking || advanced || originalDeadline != Stamp::zero(); }

    // A movie can repeat while adjacent text changes on every refresh.
    // Find a slot with room for two ticks of advance and one tick of delay.
    // The samples affect timing only. Every picture still needs a full
    // comparison before the caller may discard it as a duplicate.
    void TrackVideo(bool active) {
        active = active && period == Stamp(166667);
        if (active == trackVideo) return;
        trackVideo = active;
        probe = Probe::Prior;
        margin = checking = shifts = 0;
        probePrior = priorChanged = false;
        movingUntil = probeAfter = Stamp::zero();
    }

    // Check the input margin once a second. During steady playback a
    // slipping desktop clock can add three refreshes of age, so sample
    // the preceding refresh more often until the first copy is selected.
    bool SampleFirst() {
        if (slots != 4 || !RegularCapture() || CanRecover() || holding || latest < steadyUntil) return false;
        const auto tick = period / slots;
        if (trackVideo) {
            if (probe == Probe::Aligned && margin == 2) return false;
            if (probe == Probe::Aligned) probe = Probe::Prior;
            const auto lead = tick * (probe == Probe::Earlier ? 3 : 2);
            if (std::chrono::abs(next - latest - lead) > tick / 8 || latest < probeAfter) return false;
            start = latest;
            probePrior = probe == Probe::Prior;
            probeAfter = latest + 2*period;
            return true;
        }
        const bool probing = latest < mouseUntil && margin < 2;
        if (latest + 12*period < movingUntil) return false;
        if (latest < (probing ? probeAfter : nextCheck)) return false;
        const auto lead = tick * (probing ? 2 : latest >= motionAfter ? 1 :
            margin && nextCheck != Stamp::zero() ? margin : 3);
        if (next - latest < lead - tick/8 || next - latest > lead + tick/8) return false;
        // Mixed motion can produce one adjacent pair in an otherwise
        // irregular stream. It cannot establish a safe earlier phase.
        if (period == Stamp(166667) && !probing && latest >= motionAfter && !stableClock) {
            nextCheck = latest + period * 6;
            return false;
        }
        start = latest;
        // The middle capture can match either end of the slot. Alternate
        // endpoints while learning which refreshes share a picture.
        probePrior = probing && !probePrior;
        if (probing) probeAfter = latest + 4*period;
        nextCheck = latest + (latest >= motionAfter ? period * 6 : std::chrono::seconds(1));
        return true;
    }

    void RecoverCadence() {
        movingUntil = Stamp::zero();
        priorChanged = false;
        if (checking) {
            if (trackVideo) {
                const auto tick = period / slots;
                if (checking == 2 && !probePrior) {
                    probe = Probe::Earlier;
                } else if (next - latest > tick + tick/8) {
                    // A slow or paused video can match indefinitely. Two
                    // shifts suffice to move from the first to the third tick.
                    if (checking == 2 && shifts < 2) {
                        ++shifts;
                        next += tick;
                        if (release != Clock::time_point::min()) release += tick;
                    } else if (checking == 2) {
                        probe = Probe::Current;
                    } else if (checking == 3) {
                        next -= tick;
                        if (release != Clock::time_point::min()) release -= tick;
                        probe = Probe::Aligned;
                        margin = 2;
                    }
                }
                checking = 0;
                return;
            }
            if (ComparePrior()) {
                checking = 0;
                const auto tick = period / slots;
                if (next - latest > tick + tick/8 && margin < 2) {
                    // The previous picture still existed two refreshes
                    // later. Move one refresh into that observed margin.
                    next += tick;
                    if (release != Clock::time_point::min()) release += tick;
                    ++margin;
                    probeAfter = next;
                    probePrior = false;
                }
                return;
            }
            // Without recent presses, use a confirmed adjacent repeat
            // to take the following picture one refresh earlier. Stop as
            // soon as that last pair straddles two different pictures.
            const bool earlier = checking == 1 && latest >= motionAfter;
            if (earlier && shifts == 3) {
                // A static region must not speed up the stream indefinitely.
                checking = 0;
                return;
            }
            if (!earlier && checking < 3) {
                margin = checking;
                checking = 0;
                return;
            }
            // Four refreshes appear to span one picture. Stay one refresh
            // ahead of its end so the next press can use the last one.
            checking = 0;
            const auto tick = period / slots;
            if (next - latest > tick + tick/8) {
                next -= tick;
                if (release != Clock::time_point::min()) release -= tick;
                margin = earlier ? 0 : 2;
                if (earlier) {
                    ++shifts;
                    nextCheck = latest + period;
                }
            }
            return;
        }
        if (advanced) {
            // The early surface sampled the preceding picture. Wait for a
            // new pair of matching captures before advancing another slot.
            margin = 0;
            advanced = false;
            return;
        }
        if (originalDeadline != Stamp::zero()) {
            typingUntil = Stamp::zero();
            // Keep one refresh of observed repeat margin. A second prompt
            // mouse confirmation at 60 fps can earn a two-refresh advance.
            if (!margin || (margin == 1 && slots == 4 && mouseHold && next == latest + period)) {
                ++margin;
                originalDeadline = Stamp::zero();
                return;
            }
            if (latest + period * 15 / 100 >= originalDeadline) {
                release = Clock::time_point::min();
                originalDeadline += period;
            } else if (release != Clock::time_point::min()) {
                release -= next - originalDeadline;
            }
            next = originalDeadline;
        }
        originalDeadline = Stamp::zero();
    }

    bool AdvanceForPress(int64_t hint, Clock::time_point now) {
        // During playback, only use ticks already observed within a
        // repeated picture. A later frame can skip the next movie update.
        if (trackVideo && (!margin || hint < 0)) return false;
        if (hint) {
            const Stamp stamp(hint < 0 ? -hint : hint);
            if (latest - stamp < period) {
                if (hint > 0 && period == Stamp(166667)) {
                    if (latest >= motionAfter) firstMouse = stamp;
                    mouseUntil = latest + std::chrono::milliseconds(500);
                }
                motionAfter = latest + std::chrono::seconds(2);
            }
        }
        if (slots == 2 && !hint && !holding && originalDeadline != Stamp::zero()
            && RegularCapture() && std::chrono::abs(latest - originalDeadline) <= period / 16
            && std::chrono::abs(next - latest - period / 2) <= period / 16) {
            // A 120 fps click held for one 240 Hz refresh borrowed half
            // the next slot. Return to the old grid if this picture is
            // different. RetryRepeat restores the later slot on a match.
            originalDeadline = Stamp::zero();
            advanced = true;
            pressDeadline = next;
            next = latest;
            recoverySlots = 4;
            release = takenAt + period * 7 / 8;
            return true;
        }
        if (!hint || holding || ReleaseTime() <= now) return false;
        // At 240 Hz the picture can change every refresh. Permit a spaced
        // click to move one slot earlier, even while rechecking motion.
        // A stall or a confirmed repeat cancels this option.
        const bool motion = hint > 0 && !margin && stableClock && latest >= steadyUntil &&
            latest < movingUntil && latest - lastEarly >= 6*period;
        if (CanRecover() && !(motion && checking)) return false;
        // A key can wake the compositor before the app paints its glyph.
        // Allow one more surface halfway through the first slot after idle.
        // WGC can deliver several timestamps back to back, so also check
        // the elapsed time since the previous pickup. Then resume at 60 Hz.
        if (hint < 0 && slots == 4 && resumed != Stamp::zero() &&
            resumed + Stamp(hint) >= Stamp::zero() && resumed + Stamp(hint) < period &&
            now >= takenAt + period * 3 / 8 &&
            latest - resumed >= period / 2 - period / 32 && latest - resumed < period) {
            resumed = Stamp::zero();
            next = latest + period;
            release = Clock::time_point::min();
            return true;
        }
        const bool first = !margin && hint > 0 && firstMouse == Stamp(hint) && stableClock;
        if (!margin && !first && !motion) return false;
        if (slots == 2 && hint < 0) return false;
        const auto tick = period / slots, tolerance = tick / 8;
        const auto age = latest - Stamp(hint < 0 ? -hint : hint);
        // A press that missed the last send by a fraction of a refresh can
        // already be visible one tick before the next slot. Charge that
        // slot now and leave the following deadline on the original grid.
        // A native key response often lands two to three refreshes after
        // injection. Once a full frame has passed, advancing the next
        // slot can skip a short animation frame without catching the glyph.
        const auto earliest = motion ? 2*tick - tolerance/2 : slots == 2 ? 2*tick - tolerance
            : 2*tick + (hint < 0 ? tick/2 : margin == 2 ? Stamp::zero() : tick/4);
        const auto latestAge = (slots == 2 ? 3 : 4) * tick;
        const auto lead = next - latest;
        const bool two = (margin == 2 || first || motion) && lead >= 2*tick - tolerance && lead <= 2*tick + tolerance;
        if (!RegularCapture() ||
            (!two && (lead < tick - tolerance || lead > tick + tolerance)) ||
            age < earliest || age > latestAge) return false;
        advanced = true;
        returnMouseTick = two && !first && hint > 0 && period == Stamp(166667);
        pressDeadline = next;
        start = Stamp::zero();
        if (first || motion) lastEarly = latest;
        if (motion) checking = 0;
        if (first) {
            // One response after a quiet period can use a new picture
            // within this slot. Preserve the regular capture deadline.
            release = Clock::time_point::min();
            return true;
        }
        if (two) {
            // Rejoin one tick ahead of the old deadline to bound the return gap.
            if (!motion) margin = 1;
            next -= tick;
        }
        // A full tick of advance leaves consecutive 120 fps presentations
        // only 4 ms apart. Keep at least three quarters of a slot between
        // captures. A newer surface can still replace this pending one.
        if (slots == 2 && now < takenAt + period * 3 / 4) {
            release = takenAt + period * 3 / 4;
            return true; // Taken() charges the pending slot on release.
        }
        next += period;
        release = Clock::time_point::min();
        return true;
    }

    bool HoldForPress(int64_t press100ns, Clock::time_point now) {
        if (trackVideo && (margin != 2 || press100ns < 0)) return false;
        // In the first two refreshes after injection, a due surface often just
        // misses the response. Allow exactly one replacement, with a deadline
        // for desktops that stop updating. A negative QPC stamp marks typing.
        // Browser text can miss a later slot than a native input response.
        if (!press100ns || release != Clock::time_point::min() || period == Stamp::zero()) return false;
        if (latest < steadyUntil) return false;
        // At 120 fps, a confirmed second capture is the last opportunity for
        // this picture. Only an early send is safe once we have that margin.
        if (slots == 2 && (margin || press100ns < 0)) return false;
        const auto tick = period / slots, tolerance = tick / 8;
        auto age = press100ns < 0 ? latest + Stamp(press100ns) : latest - Stamp(press100ns);
        auto limit = 2 * tick;
        if (press100ns < 0) {
            if (CanRecover()) return false;
            limit += tolerance / 2;
            if (age > limit) age -= 2 * tick;
        }
        // With two repeats in hand the next slot can move two ticks
        // forward. A younger click can still miss the one replacement
        // allowed here, consuming the hint before its response arrives.
        const auto minimum = press100ns > 0 && period == Stamp(166667) && margin == 2
            ? tick : tick - tolerance;
        if (!RegularCapture() || age < minimum || age > limit) return false;
        // A continuously scrolling desktop can change on every capture.
        // Without a confirmed repeat, stay on grid for the rest of this
        // typing burst. Try again after a pause or a confirmed repeat.
        if (press100ns < 0) {
            const bool inBurst = latest < typingUntil;
            typingUntil = latest + std::chrono::seconds(1);
            if (inBurst) return false;
        }
        holding = true;
        start = Stamp::zero();
        mouseHold = press100ns > 0;
        release = now + tick + tick / 2;
        return true;
    }

    void Taken(Clock::time_point now = Clock::now(), bool paired = false) {
        if (recoverySlots) --recoverySlots;
        takenAt = now;
        if (start != Stamp::zero()) {
            const auto tick = period / slots;
            const auto span = latest - start;
            const auto count = (span + tick/2) / tick;
            if (paired && count > 0 && count <= 3 &&
                span >= count*tick - tick/8 && span <= count*tick + tick/8) {
                checking = static_cast<unsigned>(count);
                if (checking < 3 && !ComparePrior()) margin = 0; // restore only on a match
            }
            start = Stamp::zero();
        }
        // An intermediate surface released by the timeout consumed the slot
        // just as an on-time arrival would. Charge it exactly once.
        if (release != Clock::time_point::min()) {
            // A held frame had already reached its slot before the wait.
            if (!holding) next += period;
            holding = false;
            release = Clock::time_point::min();
        }
    }
};
