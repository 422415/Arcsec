"""Prepare a private build copy of a pinned sender for paired Lab replay only."""
import argparse
from pathlib import Path
import subprocess

lab = Path(__file__).resolve().parents[1]
senders = {
    78: "2553837c8b98333b8fe6da7e28cb5fecd4a46efd",
    79: "fa8680b467c7893f34bb9a9ce82c994ea8e70b66",
    80: "09bbed71be74c8314d9e70a6bf5fa73e62669d5c",
    81: "258c5db2dbe176d0fa823cbadd49f2facd50e6be",
    82: "64f3e3c456530da85c9e2357ef5eaf06b4831ec0",
    83: "dc4d09c350c485954893dbb2a45aa16826d24436",
    84: "e98ab9f142bb53380aa13a540788158ed5b7cf1c",
    85: "f059b6c3e499e6a0b28562751a69565b8d187fbf",
}
senders[91] = senders[82]  # Control plus bounded HEVC successors on delayed feedback.
senders[92] = senders[82]  # Keep 91 on UDP and cover established relay playback too.
senders[93] = senders[82]  # Reserve room for the spaced relay pictures.
senders[94] = senders[82]  # Use spare direct slots on long feedback stalls.
senders[95] = senders[82]  # Worker 93 with elapsed frame time credited to the first probes.
senders[96] = senders[82]  # Finish direct probe deadlines on the frame clock.
senders[97] = senders[82]  # Worker 95 with a shorter one-shot relay feedback wait.
senders[98] = senders[82]  # Credit elapsed time on healthy direct feedback gaps.
senders[99] = senders[82]  # Keep the first extended probe at the preceding probe cadence.
senders[100] = senders[82]  # Hold that cadence for one more small-window probe.
senders[101] = senders[82]  # Keep the same spacing if a burst skipped the ordinary probes.
senders[102] = senders[82]  # Avoid a second long wait on the same short ACK pause.
senders[103] = senders[82]  # Price the short probe against its own 300 ms deadline.
senders[104] = senders[82]  # Space small successors through low-rate feedback stalls.
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("base", type=int, choices=senders)
parser.add_argument("--repo", type=Path, default=lab.parent)
args = parser.parse_args()
revision = senders[args.base]

def git(*av):
    return subprocess.check_output(["git", "-C", args.repo, *av]).decode()

# Only sealed video, parity and repair datagrams go through the downlink.
# Both receipt paths keep their real authentication and sequence checks.
hooks = {
    "DirectVideo.cs": [
        (f"await socket.SendAsync({data}, stop);",
         f"await DriveReplay.Current.SendAsync(socket, {data}, stop);")
        for data in ("packet", "fragment")
    ],
    "DirectReceipts.cs": [
        ("if (Verify(bytes) is uint id && id > 0) received(id);",
         "if (Verify(bytes) is uint id && id > 0) { await DriveReplay.Current.ReceiptAsync(stop); received(id); }"),
        ("uint arrived = BinaryPrimitives.ReadUInt32BigEndian(bytes);",
         "await DriveReplay.Current.ReceiptAsync(stop);\n                        uint arrived = BinaryPrimitives.ReadUInt32BigEndian(bytes);"),
    ],
    "Session.cs": [
        ("if (input.Kind == InputKind.RequestJpeg)",
         "if (input.Kind is InputKind.VideoReceived or InputKind.VideoArrived or InputKind.DisplayedFrame)\n"
         "                            await DriveReplay.Current.ReceiptAsync(stop);\n"
         "                        if (input.Kind == InputKind.RequestJpeg)"),
    ],
}

if args.base >= 91:
    marker = "bool quietRepeat = received == repeatThrough && oldest >= 150;"
    hooks["Session.cs"].append((marker, marker + """
                        if (!directProbe && motion && healthyBeforeGap && Video is not null &&
                            currentCodec == FrameCodec.Hevc420 && received > replacedThrough &&
                            received != repeatThrough && received > stallProbeThrough &&
                            Video.BufferedAfter(received) == 0 &&
                            FeedbackProbes.Allowed(Pending, extraPictures, oldest, withProbe, targetMbps,
                                useSpareSlots: DriveBase.Number == 94, frame: DriveBase.Number >= 95 ? sent + 1 : 0,
                                elapsedBudget: DriveBase.Number >= 98))
                        {
                            directProbe = probeGroup = true;
                            probeMs = DriveBase.Number >= 99 && fps == 60
                                ? FeedbackProbes.DirectInterval(Pending, extraPictures, oldest, DriveBase.Number)
                                : FeedbackProbes.IntervalMs;
                            if (DriveBase.Number >= 101 && Pending == 10)
                                DriveReplay.Current.FirstTenPending(sent + 1, extraPictures, (int)oldest, probeMs);
                        }"""))

if args.base >= 92:
    marker = "bool directProbe = (!full || probeAge || probeGroup) && Video is not null &&"
    hooks["Session.cs"].append((marker, """if (!relayProbe && motion && Video is null && suspended is not null &&
                            currentCodec == FrameCodec.Hevc420 && firstRelay > 1 && received >= firstRelay &&
                            received > startupThrough && received > replacedThrough && received != repeatThrough &&
                            progressAt != 0 && feedback < delayLimit &&
                            FeedbackProbes.RelayAllowed(Pending, extraPictures, oldest, withProbe, targetMbps,
                                reserve: DriveBase.Number >= 93))
                        {
                            relayProbe = true;
                            probeMs = FeedbackProbes.RelayIntervalMs;
                        }
                        """ + marker))

if args.base >= 95:
    marker = "if (feedbackProbe) interval = 275;"
    hooks["Session.cs"].append((marker, """if (directProbe && probeGroup && motion && healthyBeforeGap && fps == 60 &&
                                interval <= 40 && currentCodec == FrameCodec.Hevc420 && Pending >= 5 &&
                                received > replacedThrough && received != repeatThrough && received > stallProbeThrough &&
                                Video!.BufferedAfter(received) == 0)
                                interval = FeedbackProbes.Remaining(interval, fps,
                                    Stopwatch.GetElapsedTime(timestamps[sent % History], probeStart).TotalMilliseconds);
                            """ + marker))

if args.base >= 97:
    # Keep the one successor per feedback mark and its existing byte cap.
    # On relay a 275 ms wait can outlast the entire return to UDP.
    hooks["Session.cs"].append(("if (feedbackProbe) interval = 275;",
        "if (feedbackProbe) interval = Video is null && firstRelay > 1 ? 75 : 275;"))

if args.base >= 104:
    # Keep the original final probe if the gap persists. A new ACK,
    # repair or route signal still cancels the wait and rechecks eligibility.
    marker = "if (feedbackProbe) interval = Video is null && firstRelay > 1 ? 75 : 275;"
    hooks["Session.cs"].extend([
        ("bool stallProbe = false, feedbackProbe = false;",
         "bool stallProbe = false, feedbackProbe = false, bridge = false;"),
        (marker, marker + """
                            if (feedbackProbe && Video is not null && fps == 60 && received != repeatThrough &&
                                FeedbackProbes.BridgeAllowed(Pending, extraPictures, oldest, feedback, targetMbps) &&
                                Video.BufferedAfter(received) == 0)
                            {
                                bridge = true;
                                interval = FeedbackProbes.BridgeMs;
                            }"""),
        ("if (feedbackProbe) feedbackProbeThrough = feedbackMark;",
         """if (bridge) DriveReplay.Current.Bridged(sent + 1);
                        else if (feedbackProbe) feedbackProbeThrough = feedbackMark;"""),
    ])

if args.base == 96:
    # Reuse the cancellable frame wait for the final fraction too. A receipt
    # can still wake the writer early, and the final tick never stages a frame.
    hooks["Session.cs"].extend([
        ("int delay = 6000;", "int delay = 6000;\n                bool preciseProbe = false;"),
        ("delay = Math.Max(0, interval -", """preciseProbe = directProbe && motion && fps == 60 && currentCodec == FrameCodec.Hevc420 &&
                                waitForFrame is not null && interval <= FeedbackProbes.IntervalMs;
                            delay = Math.Max(0, interval -"""),
        ("StageLatest is { } stage && delay > 1000 / fps",
         "StageLatest is { } stage && (delay > 1000 / fps || preciseProbe && delay > 0)"),
        ("due < timeout && !available.IsCompleted; due += cadence",
         "!available.IsCompleted && FeedbackProbes.Tick(due, cadence, timeout, preciseProbe) is { } tickAt; due += cadence"),
        ("var left = due - Stopwatch.GetElapsedTime(start);", "var left = tickAt - Stopwatch.GetElapsedTime(start);"),
        ("if (Stopwatch.GetElapsedTime(start) >= timeout) break;",
         "if (tickAt == timeout || Stopwatch.GetElapsedTime(start) >= timeout) break;"),
    ])

out = lab / "obj" / f"drive-{args.base}"
out.mkdir(parents=True, exist_ok=True)
names = [s for s in git("ls-tree", "--name-only", revision + ":Core").splitlines() if s.endswith(".cs")]
if not hooks.keys() <= set(names) or set(p.name for p in out.glob("*.cs")) - set(names) - {"DriveBase.g.cs"}:
    raise SystemExit("Unexpected sender file list")
for name in names:
    text = git("show", f"{revision}:Core/{name}")
    for before, after in hooks.get(name, []):
        if text.count(before) != 1:
            raise SystemExit(f"Expected one hook in {name}: {before}")
        text = text.replace(before, after)
    (out / name).write_bytes(text.encode())
(out / "DriveBase.g.cs").write_text(
    f"namespace Arcsec; internal static class DriveBase {{ internal const int Number = {args.base}; }}\n",
    encoding="ascii")
print(f"Drive v1 sender {args.base} at {revision}")
