using System.Globalization;
using System.Text.RegularExpressions;

// Compare like displays and normalize gaps for variable sample lengths.
internal sealed class Trials
{
    internal string Reason { get; private set; } = "";
    sealed record Sample(double Fps, double Short, double Long, int P95, int Hz, int Requests, int Used, double Minutes)
    {
        public bool WorseThan(Sample before) =>
            (before.Fps >= 59 && Fps < 59) || Fps < before.Fps - .5 || P95 > before.P95 + 2 ||
            Long > before.Long * 1.25 + .2 || Short > before.Short * 1.25 + .67;

        public Sample Combine(Sample other)
        {
            double mean(double a, double b) => (a * Minutes + b * other.Minutes) / (Minutes + other.Minutes);
            return new(mean(Fps,other.Fps),mean(Short,other.Short),mean(Long,other.Long),
                Math.Max(P95,other.P95),Hz,Requests+other.Requests,Used+other.Used,Minutes+other.Minutes);
        }
    }

    static Sample? Read(string report)
    {
        if (!(report.Contains("Timed round complete") || report.Contains("Manual sample complete") ||
            report.Contains("Early sample complete")) || !report.Contains("HEVC 4:2:0 1920x1080") ||
            report.Contains("Thermal pause") || report.Contains("H.264 ") || report.Contains("1280x720")) return null;
        var surface = Regex.Match(report, @"MediaCodec Surface callbacks (\d{1,6}), ([\d.]{1,6}) fps, last display [\d.]+ Hz, gaps >=50 / >=100 ms (\d{1,6}) / (\d{1,6}),");
        var latency = Regex.Match(report, @"Receipt to Surface render p50 / p95 ms \d+ / (\d{1,5})\b");
        var display = Regex.Match(report, @"Callbacks by reported display rate \(60 / 120 / other Hz\) (\d{1,6}) / (\d{1,6}) /");
        var copies = Regex.Match(report, @"relay batches requested (\d{1,6}), backup pictures used (\d{1,6})\b");
        if (!surface.Success || !latency.Success || !display.Success || !copies.Success ||
            !double.TryParse(surface.Groups[2].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var fps))
            return null;
        static int Number(Match m,int i) => int.Parse(m.Groups[i].Value, CultureInfo.InvariantCulture);
        int frames = Number(surface,1);
        int hz=Number(display,1)>=.9*frames?60:Number(display,2)>=.9*frames?120:0;
        if (fps <= 0 || hz==0 || frames / fps < 60) return null;
        double minutes=(frames-1)/fps/60;
        return new(fps, Number(surface,3)/minutes, Number(surface,4)/minutes, Number(latency,1),
            hz, Number(copies,1), Number(copies,2), minutes);
    }

    Sample? before, firstTrial;
    int lastRound, offered, expected;
    string? previousBuild;

    public int Next(int round, int installed, string report, Action<string> log, bool bundled, string build)
    {
        if (round <= lastRound) return round == lastRound ? offered : 0;
        lastRound = round;
        offered=0;
        string kind = bundled ? "profile" : "renderer";
        var current = Read(report);
        if (current == null)
        {
            Reason="Waiting for at least 60 seconds of uninterrupted 1080p HEVC at a steady display rate.";
            log($"Round {round} {kind} {installed} held, no complete HEVC sample");
            return 0;
        }
        bool worse = false, accepted = false;
        if (before != null)
        {
            if (installed == expected && previousBuild == build)
            {
                if (current.Hz != before.Hz)
                {
                    Reason=$"Hold until another {before.Hz} Hz sample is available.";
                    return 0;
                }
                // Keep the latency guard immediate. Pool early and timed samples
                // by duration so one noisy short round cannot decide a trial.
                if (firstTrial == null && current.P95 <= before.P95 + 2)
                {
                    firstTrial=current;
                    Reason=$"Checking {kind} {installed} for one more comparable round.";
                    log(Reason);
                    return 0;
                }
                if (firstTrial != null) current=firstTrial.Combine(current);
                worse=current.WorseThan(before);
                accepted=!worse;
            }
            // Retire the comparison after a decision or a different build.
            before=firstTrial=null;
        }
        bool pace = current.Hz==60 && (current.P95 > 15 || current.Fps < 59 || current.Long >= 1);
        // Android needs a higher version even to restore the previous behavior.
        offered = installed switch {
            520 when current.Requests >= 3 && current.Used == 0 => 530,
            520 when pace => 550,
            530 when worse => 570,
            530 when pace => 540,
            540 when worse => 560,
            550 when worse => 570,
            _ => 0
        };
        Reason = offered switch {
            530 => $"None of {current.Requests} relay requests helped. Space out unused backup requests.",
            540 or 550 => "Return pacing delay faster after stable arrivals at 60 Hz.",
            560 => "Trial regressed. Restore original pacing and keep spaced backups.",
            570 => "Trial regressed. Restore original pacing and backup timing.",
            _ when accepted => "Keep settings after two comparable rounds.",
            _ => "Keep current settings."
        };
        Reason = FormattableString.Invariant($"{current.Fps:F2} fps, p95 {current.P95} ms, {current.Long:F1} long gaps/min. ")+Reason;
        if (offered > installed) { before=current; expected=offered; previousBuild=build; }
        string decision = offered == 0 ? "hold" : worse ? $"restore with {offered}" : $"try {offered}";
        log($"Round {round} {kind} {installed} {current.Hz} Hz, copies {current.Used}/{current.Requests}, {decision}. {Reason}");
        return offered;
    }
}
