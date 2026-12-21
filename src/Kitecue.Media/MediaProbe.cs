using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Kitecue.Media;

public readonly record struct Rational64(long Num, long Den)
{
    public double ToDouble() => Den == 0 ? 0.0 : (double)Num / Den;

    public static Rational64 Parse(string? raw, long fallbackNum = 60, long fallbackDen = 1)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new(fallbackNum, fallbackDen);
        var parts = raw.Split('/');
        if (parts.Length == 2 &&
            long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) &&
            long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long d) && d > 0)
        {
            return new(n, d);
        }
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v > 0)
        {
            return new((long)Math.Round(v * 1000), 1000);
        }
        return new(fallbackNum, fallbackDen);
    }

    public override string ToString() => $"{Num}/{Den}";
}

public sealed record MediaProbeResult(
    string FilePath,
    int Width,
    int Height,
    Rational64 AvgFrameRate,
    Rational64 NominalFrameRate,
    Rational64 TimeBase,
    double DurationSec,
    double VideoStartTimeSec,
    bool IsVfr,
    bool HasAudio,
    int AudioSampleRate,
    int AudioChannels,
    double AudioStartTimeSec,
    double AudioOffsetFromVideoSec,
    int TotalEstimatedFrames,
    string VideoCodec,
    string AudioCodec,
    string? ColorSpace,
    int RotationDegrees);

/// <summary>
/// Safe ArgumentList-only ffprobe JSON inspector. Never uses shell command strings.
/// </summary>
public static class MediaProbe
{
    public static MediaProbeResult Probe(string ffprobeExe, string mediaPath)
    {
        if (!File.Exists(ffprobeExe)) throw new FileNotFoundException("ffprobe.exe not found.", ffprobeExe);
        if (!File.Exists(mediaPath)) throw new FileNotFoundException("Media file not found.", mediaPath);

        var (exit, stdout, stderr) = SafeProcessRunner.Run(ffprobeExe,
        [
            "-v", "quiet",
            "-print_format", "json",
            "-show_format",
            "-show_streams",
            mediaPath
        ]);

        if (exit != 0 || string.IsNullOrWhiteSpace(stdout))
            throw new InvalidOperationException($"ffprobe failed ({exit}): {stderr}");

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;

        int width = 0, height = 0, rotation = 0;
        Rational64 avgFps = new(60, 1), nomFps = new(60, 1), tb = new(1, 60);
        double vStart = 0, vDur = 0;
        string vCodec = "", aCodec = "";
        string? colorSpace = null;
        bool hasAudio = false;
        int aRate = 0, aCh = 0;
        double aStart = 0;
        int nbFrames = 0;

        if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in streams.EnumerateArray())
            {
                string type = s.TryGetProperty("codec_type", out var ct) ? ct.GetString() ?? "" : "";
                if (type == "video" && width == 0)
                {
                    width = s.TryGetProperty("width", out var w) ? w.GetInt32() : 0;
                    height = s.TryGetProperty("height", out var h) ? h.GetInt32() : 0;
                    avgFps = Rational64.Parse(s.TryGetProperty("avg_frame_rate", out var af) ? af.GetString() : null);
                    nomFps = Rational64.Parse(s.TryGetProperty("r_frame_rate", out var rf) ? rf.GetString() : null);
                    tb = Rational64.Parse(s.TryGetProperty("time_base", out var tbe) ? tbe.GetString() : null, 1, 60);
                    vStart = ParseDoubleProp(s, "start_time");
                    vDur = ParseDoubleProp(s, "duration");
                    vCodec = s.TryGetProperty("codec_name", out var vc) ? vc.GetString() ?? "" : "";
                    colorSpace = s.TryGetProperty("color_space", out var cs) ? cs.GetString() : null;
                    if (s.TryGetProperty("nb_frames", out var nf) && int.TryParse(nf.GetString(), out int nfi))
                        nbFrames = nfi;
                    if (s.TryGetProperty("tags", out var tags) && tags.TryGetProperty("rotate", out var rot))
                        int.TryParse(rot.ToString(), out rotation);
                }
                else if (type == "audio" && !hasAudio)
                {
                    hasAudio = true;
                    aCodec = s.TryGetProperty("codec_name", out var ac) ? ac.GetString() ?? "" : "";
                    if (s.TryGetProperty("sample_rate", out var sr)) int.TryParse(sr.GetString(), out aRate);
                    if (s.TryGetProperty("channels", out var ch)) aCh = ch.GetInt32();
                    aStart = ParseDoubleProp(s, "start_time");
                }
            }
        }

        double fmtDur = 0;
        if (root.TryGetProperty("format", out var fmt))
            fmtDur = ParseDoubleProp(fmt, "duration");

        double dur = vDur > 0 ? vDur : fmtDur;
        bool isVfr = Math.Abs(avgFps.ToDouble() - nomFps.ToDouble()) > 0.15;
        if (nbFrames <= 0 && dur > 0)
            nbFrames = (int)Math.Round(dur * avgFps.ToDouble());

        return new MediaProbeResult(
            FilePath: Path.GetFullPath(mediaPath),
            Width: width,
            Height: height,
            AvgFrameRate: avgFps,
            NominalFrameRate: nomFps,
            TimeBase: tb,
            DurationSec: dur,
            VideoStartTimeSec: vStart,
            IsVfr: isVfr,
            HasAudio: hasAudio,
            AudioSampleRate: aRate,
            AudioChannels: aCh,
            AudioStartTimeSec: aStart,
            AudioOffsetFromVideoSec: hasAudio ? aStart - vStart : 0.0,
            TotalEstimatedFrames: nbFrames,
            VideoCodec: vCodec,
            AudioCodec: aCodec,
            ColorSpace: colorSpace,
            RotationDegrees: rotation);
    }

    private static double ParseDoubleProp(JsonElement obj, string name)
    {
        if (obj.TryGetProperty(name, out var el) &&
            double.TryParse(el.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
        {
            return d;
        }
        return 0.0;
    }
}

public static class SafeProcessRunner
{
    public static (int ExitCode, string StdOut, string StdErr) Run(
        string exePath, IEnumerable<string> args, int timeoutMs = 120000, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {exePath}");
        using var reg = ct.Register(() =>
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        });

        var outTask = p.StandardOutput.ReadToEndAsync(ct);
        var errTask = p.StandardError.ReadToEndAsync(ct);
        bool exited = p.WaitForExit(timeoutMs);
        if (!exited)
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"{Path.GetFileName(exePath)} timed out after {timeoutMs} ms.");
        }
        return (p.ExitCode, outTask.GetAwaiter().GetResult(), errTask.GetAwaiter().GetResult());
    }
}
