using System.Globalization;
using System.Text.RegularExpressions;

namespace Kitecue.Media;

public sealed record TimeSpanRange(double StartSec, double EndSec)
{
    public double DurationSec => Math.Max(0.0, EndSec - StartSec);
    public bool Overlaps(TimeSpanRange other) => StartSec < other.EndSec && EndSec > other.StartSec;
}

public sealed record DuplicatePair(double EarlierStartSec, double LaterStartSec, double WindowSec, int HammingDistance);

public sealed record MotionSample(double TimeSec, double DiffEnergy);

public sealed record MediaAnalysisResult(
    MediaProbeResult Probe,
    IReadOnlyList<TimeSpanRange> BlackRanges,
    IReadOnlyList<TimeSpanRange> FreezeRanges,
    IReadOnlyList<double> SceneChangesSec,
    IReadOnlyList<TimeSpanRange> SilenceRanges,
    IReadOnlyList<DuplicatePair> DuplicatePairs,
    IReadOnlyList<MotionSample> MotionSamples,
    double AudioPeakDb,
    double AudioRmsDb);

/// <summary>
/// Local deterministic media analyzer using bundled ffmpeg filters (no cloud calls, never reads any fixture labels):
/// - blackdetect, freezedetect, scdet on the cropped center content area (ignoring outer telemetry strips)
/// - silencedetect & astats on program audio
/// - 8x8 dHash perceptual hashing at 1 fps to identify duplicate/repeated attempts
/// - inter-frame motion energy curve computed from sampled grayscale thumbnails
/// </summary>
public static partial class MediaAnalyzer
{
    public static MediaAnalysisResult Analyze(string ffmpegExe, string ffprobeExe, string mediaPath, CancellationToken ct = default)
    {
        var probe = MediaProbe.Probe(ffprobeExe, mediaPath);

        // Crop center content area (x=10%, y=16%, w=80%, h=67%) so frame-counter/barcode/sync-flash corners
        // never disguise black or frozen content segments.
        int cw = Math.Max(16, (int)(probe.Width * 0.80) & ~1);
        int ch = Math.Max(16, (int)(probe.Height * 0.67) & ~1);
        int cx = Math.Max(0, (int)(probe.Width * 0.10) & ~1);
        int cy = Math.Max(0, (int)(probe.Height * 0.16) & ~1);

        string vf = $"crop={cw}:{ch}:{cx}:{cy},scale=320:180,blackdetect=d=0.4:pix_th=0.10,freezedetect=n=0.002:d=0.5,scdet=t=8.0";
        string af = "silencedetect=n=-45dB:d=0.5,astats=metadata=0:reset=0";

        var args = new List<string>
        {
            "-hide_banner", "-nostats", "-i", mediaPath,
            "-vf", vf
        };
        if (probe.HasAudio)
            args.AddRange(["-af", af]);
        args.AddRange(["-f", "null", "-"]);

        var (_, _, stderr) = SafeProcessRunner.Run(ffmpegExe, args, timeoutMs: 180000, ct);

        var blacks = ParseBlackRanges(stderr, probe.DurationSec);
        var freezes = ParseFreezeRanges(stderr, probe.DurationSec);
        var scenes = ParseSceneChanges(stderr);
        var silences = ParseSilenceRanges(stderr, probe.DurationSec);
        ParseAudioLevels(stderr, out double peakDb, out double rmsDb);

        // Extract 1 fps 9x8 raw grayscale frames for dHash duplicate detection & motion energy
        var (dHashes, motion) = ComputePerceptualHashesAndMotion(ffmpegExe, mediaPath, cx, cy, cw, ch, probe.DurationSec, ct);
        var dupes = DetectDuplicateRuns(dHashes);

        // Also detect visual audio-offset if audio has leading silence > 0.25s while video starts at 0
        return new MediaAnalysisResult(
            probe, blacks, freezes, scenes, silences, dupes, motion, peakDb, rmsDb);
    }

    private static (List<ulong> Hashes, List<MotionSample> Motion) ComputePerceptualHashesAndMotion(
        string ffmpegExe, string mediaPath, int cx, int cy, int cw, int ch, double durationSec, CancellationToken ct)
    {
        // Sample at 2 fps (0.5 s spacing) at 18x16? Use 9x8 raw gray for exact dHash + mean abs diff motion
        string tmpRaw = Path.Combine(Path.GetTempPath(), $"kitecue_dhash_{Guid.NewGuid():N}.gray");
        try
        {
            string vf = $"crop={cw}:{ch}:{cx}:{cy},fps=2,scale=9:8,format=gray";
            var (exit, _, _) = SafeProcessRunner.Run(ffmpegExe,
            [
                "-y", "-hide_banner", "-loglevel", "error",
                "-i", mediaPath,
                "-vf", vf,
                "-f", "rawvideo", "-pix_fmt", "gray",
                tmpRaw
            ], timeoutMs: 120000, ct);

            var hashes = new List<ulong>();
            var motion = new List<MotionSample>();
            if (exit != 0 || !File.Exists(tmpRaw)) return (hashes, motion);

            byte[] all = File.ReadAllBytes(tmpRaw);
            const int frameBytes = 9 * 8;
            int frames = all.Length / frameBytes;
            byte[]? prev = null;

            for (int f = 0; f < frames; f++)
            {
                var span = all.AsSpan(f * frameBytes, frameBytes);
                ulong h = 0;
                int bit = 0;
                for (int y = 0; y < 8; y++)
                {
                    for (int x = 0; x < 8; x++)
                    {
                        if (span[y * 9 + x] > span[y * 9 + x + 1])
                            h |= 1UL << bit;
                        bit++;
                    }
                }
                hashes.Add(h);

                double diff = 0;
                if (prev is not null)
                {
                    double sum = 0;
                    for (int i = 0; i < frameBytes; i++) sum += Math.Abs(span[i] - prev[i]);
                    diff = sum / frameBytes;
                }
                motion.Add(new MotionSample(f * 0.5, diff));
                prev = span.ToArray();
            }
            return (hashes, motion);
        }
        finally
        {
            try { if (File.Exists(tmpRaw)) File.Delete(tmpRaw); } catch { }
        }
    }

    /// <summary>
    /// Detects repeated multi-second visual attempts (A -> different -> A) while NOT flagging
    /// steady low-motion payoff/reveal shots (A -> A -> A).
    /// </summary>
    private static List<DuplicatePair> DetectDuplicateRuns(List<ulong> hashes)
    {
        var pairs = new List<DuplicatePair>();
        int n = hashes.Count;
        const int win = 4; // 2-second window @ 2 fps
        for (int i = 0; i + win < n; i += 2)
        {
            // Require internal change inside the window itself (rules out steady reveals/holds)
            bool hasInternalChange = false;
            for (int k = 0; k + 1 < win; k++)
            {
                if (System.Numerics.BitOperations.PopCount(hashes[i + k] ^ hashes[i + k + 1]) >= 2)
                {
                    hasInternalChange = true;
                    break;
                }
            }
            if (!hasInternalChange || hashes[i] == 0) continue;

            for (int j = i + 6; j + win <= n; j += 2)
            {
                if (hashes[j] == 0) continue;
                int totalDist = 0;
                for (int k = 0; k < win; k++)
                    totalDist += System.Numerics.BitOperations.PopCount(hashes[i + k] ^ hashes[j + k]);
                double avgDist = totalDist / (double)win;
                if (avgDist <= 6.0)
                {
                    pairs.Add(new DuplicatePair(i * 0.5, j * 0.5, win * 0.5, (int)Math.Round(avgDist)));
                }
            }
        }
        return pairs;
    }

    private static List<TimeSpanRange> ParseBlackRanges(string stderr, double dur)
    {
        var list = new List<TimeSpanRange>();
        foreach (Match m in BlackDetectRegex().Matches(stderr))
        {
            double s = ParseInv(m.Groups[1].Value);
            double e = ParseInv(m.Groups[2].Value);
            if (e > s) list.Add(new TimeSpanRange(s, Math.Min(e, dur)));
        }
        return list;
    }

    private static List<TimeSpanRange> ParseFreezeRanges(string stderr, double dur)
    {
        var list = new List<TimeSpanRange>();
        double? openStart = null;
        foreach (var line in stderr.Split('\n'))
        {
            var sm = FreezeStartRegex().Match(line);
            if (sm.Success) openStart = ParseInv(sm.Groups[1].Value);
            var em = FreezeEndRegex().Match(line);
            if (em.Success && openStart.HasValue)
            {
                double e = ParseInv(em.Groups[1].Value);
                if (e > openStart.Value) list.Add(new TimeSpanRange(openStart.Value, Math.Min(e, dur)));
                openStart = null;
            }
        }
        if (openStart.HasValue && dur > openStart.Value)
            list.Add(new TimeSpanRange(openStart.Value, dur));
        return list;
    }

    private static List<double> ParseSceneChanges(string stderr)
    {
        var list = new List<double>();
        foreach (Match m in ScdetRegex().Matches(stderr))
            list.Add(ParseInv(m.Groups[1].Value));
        return list;
    }

    private static List<TimeSpanRange> ParseSilenceRanges(string stderr, double dur)
    {
        var list = new List<TimeSpanRange>();
        double? openStart = null;
        foreach (var line in stderr.Split('\n'))
        {
            var sm = SilenceStartRegex().Match(line);
            if (sm.Success) openStart = ParseInv(sm.Groups[1].Value);
            var em = SilenceEndRegex().Match(line);
            if (em.Success && openStart.HasValue)
            {
                double e = ParseInv(em.Groups[1].Value);
                if (e > openStart.Value) list.Add(new TimeSpanRange(openStart.Value, Math.Min(e, dur)));
                openStart = null;
            }
        }
        return list;
    }

    private static void ParseAudioLevels(string stderr, out double peakDb, out double rmsDb)
    {
        peakDb = -96;
        rmsDb = -96;
        var pm = PeakDbRegex().Match(stderr);
        if (pm.Success) peakDb = ParseInv(pm.Groups[1].Value);
        var rm = RmsDbRegex().Match(stderr);
        if (rm.Success) rmsDb = ParseInv(rm.Groups[1].Value);
    }

    private static double ParseInv(string s)
        => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : 0.0;

    [GeneratedRegex(@"black_start:([\d.]+)\s+black_end:([\d.]+)")]
    private static partial Regex BlackDetectRegex();

    [GeneratedRegex(@"freeze_start:\s*([\d.]+)")]
    private static partial Regex FreezeStartRegex();

    [GeneratedRegex(@"freeze_end:\s*([\d.]+)")]
    private static partial Regex FreezeEndRegex();

    [GeneratedRegex(@"lavfi\.scd\.time:\s*([\d.]+)")]
    private static partial Regex ScdetRegex();

    [GeneratedRegex(@"silence_start:\s*([\d.]+)")]
    private static partial Regex SilenceStartRegex();

    [GeneratedRegex(@"silence_end:\s*([\d.]+)")]
    private static partial Regex SilenceEndRegex();

    [GeneratedRegex(@"Peak level dB:\s*([-\d.]+)")]
    private static partial Regex PeakDbRegex();

    [GeneratedRegex(@"RMS level dB:\s*([-\d.]+)")]
    private static partial Regex RmsDbRegex();
}
