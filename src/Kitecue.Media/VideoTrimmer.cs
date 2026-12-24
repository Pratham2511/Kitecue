using System.Globalization;

namespace Kitecue.Media;

public sealed record VideoTrimOutcome(
    bool Succeeded,
    bool Verified,
    bool NeedsClarification,
    string Message,
    string? OutputPath = null,
    double ExpectedDurationSec = 0,
    double ActualDurationSec = 0);

/// <summary>
/// Safe, non-overwriting FFmpeg video trimmer using ArgumentList-only SafeProcessRunner
/// and MediaProbe verification. Runs off the UI thread and respects cancellation and timeout budgets.
/// </summary>
public static class VideoTrimmer
{
    public static readonly HashSet<string> AllowedVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".mkv", ".avi", ".webm", ".m4v", ".wmv", ".mts", ".m2ts", ".ts", ".flv", ".mpg", ".mpeg"
    };

    public static bool IsAllowedVideoFile(string path) =>
        !string.IsNullOrWhiteSpace(path) && AllowedVideoExtensions.Contains(Path.GetExtension(path));

    public static bool TryParseTimestampSeconds(string? raw, out double seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        if (s.EndsWith("s", StringComparison.OrdinalIgnoreCase) && !s.Contains(':'))
            s = s[..^1].Trim();

        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double direct))
        {
            if (double.IsNaN(direct) || double.IsInfinity(direct) || direct < 0) return false;
            seconds = direct;
            return true;
        }

        string[] parts = s.Split(':');
        if (parts.Length is 2 or 3)
        {
            double total = 0;
            for (int i = 0; i < parts.Length; i++)
            {
                bool isLast = i == parts.Length - 1;
                if (isLast)
                {
                    if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out double sec) ||
                        double.IsNaN(sec) || double.IsInfinity(sec) || sec < 0 || sec >= 60)
                        return false;
                    total = total * 60 + sec;
                }
                else
                {
                    if (!int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int unit) ||
                        unit < 0 || (i > 0 && unit >= 60))
                        return false;
                    total = total * 60 + unit;
                }
            }
            seconds = total;
            return true;
        }

        return false;
    }

    public static IReadOnlyList<string> GetDefaultSearchDirectories()
    {
        var dirs = new List<string>();
        string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        foreach (string d in new[] { videos, downloads, desktop })
        {
            if (!string.IsNullOrWhiteSpace(d) && Directory.Exists(d) &&
                !dirs.Contains(d, StringComparer.OrdinalIgnoreCase))
            {
                dirs.Add(d);
            }
        }
        return dirs;
    }

    public static (string? ResolvedPath, bool NeedsClarification, string? Error) ResolveInputVideo(
        string rawInput,
        IEnumerable<string>? searchDirectories = null)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
            return (null, true, "Which video file should I trim?");

        string trimmed = rawInput.Trim().Trim('"');
        if (trimmed.IndexOfAny(['\0', '\r', '\n']) >= 0)
            return (null, false, "Invalid video file path.");

        bool hasPathSeparators = trimmed.Contains(Path.DirectorySeparatorChar) ||
                                 trimmed.Contains(Path.AltDirectorySeparatorChar) ||
                                 Path.IsPathRooted(trimmed);

        if (hasPathSeparators)
        {
            string full;
            try { full = Path.GetFullPath(trimmed); }
            catch { return (null, false, $"Invalid video file path '{trimmed}'."); }

            if (!File.Exists(full))
                return (null, true, $"I couldn't find '{trimmed}'. Which video file should I trim?");
            if (!IsAllowedVideoFile(full))
                return (null, false, $"'{Path.GetFileName(full)}' is not a supported video file type.");
            return (full, false, null);
        }

        // Bare filename: if an explicit extension is given, reject non-video extensions immediately.
        string givenExt = Path.GetExtension(trimmed);
        if (!string.IsNullOrEmpty(givenExt) && !AllowedVideoExtensions.Contains(givenExt))
            return (null, false, $"'{trimmed}' is not a supported video file type.");

        var dirs = (searchDirectories ?? GetDefaultSearchDirectories()).Where(Directory.Exists).ToList();
        var matches = new List<string>();
        foreach (string dir in dirs)
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir))
                {
                    if (!IsAllowedVideoFile(file)) continue;
                    string fn = Path.GetFileName(file);
                    string stem = Path.GetFileNameWithoutExtension(file);
                    if (fn.Equals(trimmed, StringComparison.OrdinalIgnoreCase) ||
                        (string.IsNullOrEmpty(givenExt) && stem.Equals(trimmed, StringComparison.OrdinalIgnoreCase)))
                    {
                        matches.Add(Path.GetFullPath(file));
                    }
                }
            }
            catch { }
        }

        if (matches.Count == 0)
            return (null, true, $"I couldn't find '{trimmed}' in Videos, Downloads, or Desktop. Please give the full path or filename.");

        if (matches.Count > 1)
        {
            string list = string.Join(", ", matches.Take(4).Select(m => $"{Path.GetFileName(Path.GetDirectoryName(m))}\\{Path.GetFileName(m)}"));
            return (null, true, $"I found multiple matching videos ({list}). Which one should I trim?");
        }

        return (matches[0], false, null);
    }

    public static string BuildNonOverwritingOutputPath(string sourcePath, DateTimeOffset nowLocal)
    {
        string dir = Path.GetDirectoryName(sourcePath) ?? Environment.CurrentDirectory;
        string stem = Path.GetFileNameWithoutExtension(sourcePath);
        string stamp = nowLocal.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string candidate = Path.Combine(dir, $"{stem}-trimmed-{stamp}.mp4");
        int suffix = 1;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(dir, $"{stem}-trimmed-{stamp}-{suffix++}.mp4");
        }
        return candidate;
    }

    public static Task<VideoTrimOutcome> TrimAsync(
        string ffmpegExe,
        string ffprobeExe,
        string input,
        string startRaw,
        string endRaw,
        int timeoutMs,
        CancellationToken ct,
        IEnumerable<string>? searchDirectories = null)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(ffmpegExe))
                return new VideoTrimOutcome(false, false, false, "FFmpeg was not found in the Kdenlive installation.");
            if (!File.Exists(ffprobeExe))
                return new VideoTrimOutcome(false, false, false, "FFprobe was not found in the Kdenlive installation.");

            if (!TryParseTimestampSeconds(startRaw, out double startSec))
                return new VideoTrimOutcome(false, false, false, $"Invalid start time '{startRaw}'. Use seconds or MM:SS / HH:MM:SS.");
            if (!TryParseTimestampSeconds(endRaw, out double endSec))
                return new VideoTrimOutcome(false, false, false, $"Invalid end time '{endRaw}'. Use seconds or MM:SS / HH:MM:SS.");
            if (endSec <= startSec)
                return new VideoTrimOutcome(false, false, false, $"End time ({endRaw}) must be greater than start time ({startRaw}).");

            var (sourcePath, needsClarification, resolveErr) = ResolveInputVideo(input, searchDirectories);
            if (sourcePath is null)
                return new VideoTrimOutcome(false, false, needsClarification, resolveErr ?? "Video file not found.");

            MediaProbeResult srcProbe;
            try
            {
                srcProbe = MediaProbe.Probe(ffprobeExe, sourcePath);
            }
            catch (Exception ex)
            {
                return new VideoTrimOutcome(false, false, false, $"Could not read video metadata: {ex.Message}");
            }

            if (srcProbe.DurationSec > 0 && startSec >= srcProbe.DurationSec)
                return new VideoTrimOutcome(false, false, false, $"Start time ({startSec:0.##}s) is past the video length ({srcProbe.DurationSec:0.##}s).");
            if (srcProbe.DurationSec > 0 && endSec > srcProbe.DurationSec + 0.5)
                return new VideoTrimOutcome(false, false, false, $"End time ({endSec:0.##}s) exceeds the video length ({srcProbe.DurationSec:0.##}s).");

            double clampedEnd = srcProbe.DurationSec > 0 ? Math.Min(endSec, srcProbe.DurationSec) : endSec;
            double expectedDuration = clampedEnd - startSec;
            if (expectedDuration <= 0.05)
                return new VideoTrimOutcome(false, false, false, "Trim range is too short.");

            string outputPath = BuildNonOverwritingOutputPath(sourcePath, DateTimeOffset.Now);
            string startArg = startSec.ToString("0.###", CultureInfo.InvariantCulture);
            string endArg = clampedEnd.ToString("0.###", CultureInfo.InvariantCulture);

            var args = new[]
            {
                "-ss", startArg,
                "-to", endArg,
                "-i", sourcePath,
                "-c:v", "libx264",
                "-crf", "18",
                "-c:a", "aac",
                "-n",
                outputPath
            };

            ct.ThrowIfCancellationRequested();
            var (exit, _, stderr) = SafeProcessRunner.Run(ffmpegExe, args, Math.Max(15_000, timeoutMs), ct);
            if (exit != 0 || !File.Exists(outputPath))
            {
                string detail = string.IsNullOrWhiteSpace(stderr) ? $"exit {exit}" : stderr.Split('\n').LastOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? $"exit {exit}";
                return new VideoTrimOutcome(false, false, false, $"FFmpeg trim failed: {detail}", outputPath, expectedDuration, 0);
            }

            MediaProbeResult outProbe;
            try
            {
                outProbe = MediaProbe.Probe(ffprobeExe, outputPath);
            }
            catch (Exception ex)
            {
                return new VideoTrimOutcome(true, false, false, $"Trimmed file was written to '{outputPath}', but verification failed: {ex.Message}", outputPath, expectedDuration, 0);
            }

            double delta = Math.Abs(outProbe.DurationSec - expectedDuration);
            bool verified = outProbe.DurationSec > 0 && delta <= 0.5;
            string msg = verified
                ? $"Trimmed video saved to '{Path.GetFileName(outputPath)}' ({outProbe.DurationSec:0.00}s, expected {expectedDuration:0.00}s)."
                : $"Trimmed file '{Path.GetFileName(outputPath)}' length ({outProbe.DurationSec:0.00}s) differed from expected ({expectedDuration:0.00}s) by {delta:0.00}s.";

            return new VideoTrimOutcome(true, verified, false, msg, outputPath, expectedDuration, outProbe.DurationSec);
        }, ct);
    }
}
