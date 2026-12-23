# Drive v1

This optional motion worker runs one fixed 105-second sequence per round. The clock starts on the first encrypted UDP video packet. The remainder of the round is clear. Only the Lab worker uses this sequence. The normal station, real desktop sharing and other applications keep their usual network paths.

The sequence combines selected arrival gaps and sender waits from a cellular drive. Four windows queue encrypted video and release it in order, four discard video including parity and retransmissions, and fourteen delay receipt processing. The gaps between episodes are shortened. The loss windows are deliberate stress tests. Summary logs cannot reconstruct packet loss or identify the cause of each pause. The real connection still contributes its own delay and loss. The relay stays available for recovery.

## Build and check

From the checkout root with Python 3 and the Lab prerequisites, prepare the sender from local Git history. The generated files live in the ignored Lab/obj directory. Use the same sender number in both commands.

```powershell
python -B Lab/Drive/prepare.py 78
dotnet publish Lab/Night.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DriveBase=78 -o Lab/bin/drive-78
$check = Start-Process -FilePath Lab/bin/drive-78/ArcsecNight.exe -ArgumentList '--drive-check' -WindowStyle Hidden -Wait -PassThru
if ($check.ExitCode) { throw 'Drive check failed' }
```

Worker 86 uses sender 78. Replace 78 throughout with 79 for worker 87 and earlier HEVC recovery, or with 80 for worker 88, which also processes receipts separately from paced repairs.

For the lost recovery frame trial, use sender 82 for the control (worker 89) and sender 83 for the comparison (worker 90). Sender 83 can resend the HEVC recovery frame once if the phone repeats its last receipt after at least 340 ms without progress.

Worker 91 uses `-p:DriveBase=91` with sender 82 and one change to HEVC on direct video. When a healthy feedback path goes quiet, the sender can continue with a fresh picture every 65 ms within its byte and history limits. Repeated or selective receipts leave recovery to the existing repair logic. Compare with worker 89.

Worker 92 keeps worker 91's UDP behavior. Once the phone acknowledges new HEVC video on the relay, the host can send up to three more pictures at 45 ms intervals during a feedback pause. It keeps the relay's 36 KB and ten-picture limits. Compare with worker 91.

Worker 93 lets those spaced sends use up to 180 ms of video at the target bitrate, capped at 60 KB including outstanding pictures. The ordinary relay window stays at 36 KB or less. Compare with worker 92.

Worker 94 allows up to three more spaced UDP pictures when a small initial group leaves room. It keeps the 17 outstanding picture limit, byte budget, 800 ms age limit and repair reserve. Compare with worker 93.

Worker 95 uses worker 93's limits. On an established 60 fps HEVC path it counts up to one elapsed frame toward the first 20 and 40 ms UDP probe timers. Later probes still wait 65 ms. If only the byte budget blocked a spaced picture, the optional byteStop field records the attempt with the oldest pending picture. The four numbers give the next frame number, pending age in ms, projected bytes and byte limit.

Worker 96 uses worker 95's timers and budgets. A direct HEVC probe at 60 fps finishes its wait on the same high-resolution timer that stages the preceding frames. A receipt can wake the sender early. The last tick only ends the wait.

Worker 97 starts from worker 95. On a relay detour the one permitted feedback probe can follow a 75 ms wait. The limits on outstanding frames and bytes stay the same.

Worker 98 keeps worker 97's relay timing. When direct HEVC was healthy before feedback stalled, the byte limit for spaced probes can rise with the age of the oldest unacknowledged frame from 300 to 450 ms of target bitrate. The 192 KiB ceiling and repair reserve still apply.

All workers use the same view-only motion library as the Lab. The self-check sends encrypted dummy data over loopback and skips the clean intervals. It does not launch a station or measure Android rendering.

## Compare

Use a staged worker in an opted-in paired session. Keep the Android renderer, profile, display rate and automatic quality consistent across the Windows pair. Hold the Windows worker fixed for renderer comparisons.

Match each completed report to the same round's `.host` and `.drive` files. In the latter, each bit from low to high records activity in one scheduled window. A full pass has `mask=3FFFFF/3FFFFF`, at least 105000 ms, no overflow and equal queued and released counts. Keep interrupted and partial results separate. Compare recovery after the imposed pauses, rendered FPS, gap counts per minute and receipt-to-Surface latency. Validate promising results on the ordinary network before promotion.
