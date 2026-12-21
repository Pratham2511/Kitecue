using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Security.Cryptography;
using System.Speech.Synthesis;
using System.Text.Json;

namespace Kitecue.FixtureGen;

internal sealed record PhaseSpec(
    string Name,
    double StartSec,
    double EndSec,
    string BgColor,
    string AccentColor,
    int ToneHz,
    string Pattern,
    string BannerText);

internal sealed record FixtureTruth(
    string SeedName,
    int Width,
    int Height,
    double NominalFps,
    double DurationSec,
    bool IsVfr,
    double AudioOffsetSec,
    double SpokenStopSec,
    double SyncFlashPeriodSec,
    IReadOnlyList<PhaseSpec> Phases);

public static class Program
{
    public static int Main(string[] args)
    {
        var outRoot = Path.GetFullPath(".work/fixtures");
        string? ffmpegPath = null;
        var seeds = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--out" && i + 1 < args.Length) outRoot = Path.GetFullPath(args[++i]);
            else if (args[i] == "--ffmpeg" && i + 1 < args.Length) ffmpegPath = args[++i];
            else if (args[i] == "--seed" && i + 1 < args.Length) seeds.Add(args[++i]);
        }

        if (seeds.Count == 0)
        {
            seeds.AddRange(["1", "2", "vfr"]);
        }

        ffmpegPath ??= DiscoverFfmpeg();
        if (string.IsNullOrEmpty(ffmpegPath) || !File.Exists(ffmpegPath))
        {
            Console.Error.WriteLine("ERROR: Could not locate ffmpeg.exe. Pass --ffmpeg <path>.");
            return 2;
        }

        Console.WriteLine($"Using ffmpeg: {ffmpegPath}");
        Console.WriteLine($"Output root:  {outRoot}");

        foreach (var seed in seeds)
        {
            switch (seed.ToLowerInvariant())
            {
                case "1":
                    GenerateFixture(ffmpegPath, Path.Combine(outRoot, "seed1"), BuildSeed1(), isVfr: false);
                    break;
                case "2":
                    GenerateFixture(ffmpegPath, Path.Combine(outRoot, "seed2"), BuildSeed2(), isVfr: false);
                    break;
                case "vfr":
                    GenerateFixture(ffmpegPath, Path.Combine(outRoot, "vfr"), BuildVfrSeed(), isVfr: true);
                    break;
                default:
                    Console.Error.WriteLine($"Unknown seed: {seed}");
                    return 3;
            }
        }

        Console.WriteLine("All requested fixtures generated successfully.");
        return 0;
    }

    private static FixtureTruth BuildSeed1() => new(
        SeedName: "seed1",
        Width: 1920,
        Height: 1080,
        NominalFps: 60.0,
        DurationSec: 96.0,
        IsVfr: false,
        AudioOffsetSec: 0.0,
        SpokenStopSec: 52.0,
        SyncFlashPeriodSec: 4.0,
        Phases:
        [
            new("forbidden", 0, 30, "#7A1C1C", "#FF6B6B", 220, "sweep_lr", "INTRO (FORBIDDEN 0-30s)"),
            new("broken", 30, 35, "#8C3B00", "#FFA477", 330, "jitter_split", "BROKEN PART"),
            new("duplicate_attempts", 35, 48, "#2C3E50", "#95A5A6", 392, "repeat3", "DUPLICATE ATTEMPT"),
            new("progress", 48, 62, "#0E4D64", "#45DDBD", 523, "rise_blocks", "WORK IN PROGRESS"),
            new("freeze", 62, 67, "#3B3B58", "#B8B8D1", 0, "freeze", "FROZEN FRAME"),
            new("repair", 67, 80, "#145A32", "#BCF9EA", 659, "assemble", "FINAL REPAIR"),
            new("reveal", 80, 91, "#10172A", "#45DDBD", 440, "stable_payoff", "REPAIR COMPLETE"),
            new("black", 91, 96, "#000000", "#000000", 0, "black", "")
        ]);

    private static FixtureTruth BuildSeed2() => new(
        SeedName: "seed2",
        Width: 1920,
        Height: 1080,
        NominalFps: 60.0,
        DurationSec: 96.0,
        IsVfr: false,
        AudioOffsetSec: 0.0,
        SpokenStopSec: 50.0,
        SyncFlashPeriodSec: 4.0,
        Phases:
        [
            new("forbidden", 0, 30, "#4A154B", "#E066FF", 247, "sweep_lr", "INTRO S2 (FORBIDDEN)"),
            new("broken", 30, 36, "#7F2A3C", "#FF8A65", 349, "jitter_split", "DAMAGED PANEL"),
            new("duplicate_attempts", 36, 46, "#34495E", "#BDC3C7", 415, "repeat2", "RETRY ATTEMPT"),
            new("progress", 46, 59, "#1B4F72", "#5DADE2", 554, "rise_blocks", "BUILDING FIX"),
            new("freeze", 59, 65, "#4A4A4A", "#CCCCCC", 0, "freeze", "STALLED FRAME"),
            new("repair", 65, 78, "#1E8449", "#82E0AA", 698, "assemble", "FINAL ASSEMBLY"),
            new("reveal", 78, 89, "#0B192C", "#FFD166", 466, "stable_payoff", "FINISHED RESULT"),
            new("black", 89, 96, "#000000", "#000000", 0, "black", "")
        ]);

    private static FixtureTruth BuildVfrSeed() => new(
        SeedName: "vfr",
        Width: 1920,
        Height: 1080,
        NominalFps: 60.0,
        DurationSec: 96.0,
        IsVfr: true,
        AudioOffsetSec: 0.5,
        SpokenStopSec: 52.0,
        SyncFlashPeriodSec: 4.0,
        Phases: BuildSeed1().Phases);

    private static void GenerateFixture(string ffmpegPath, string outDir, FixtureTruth truth, bool isVfr)
    {
        Directory.CreateDirectory(outDir);
        var truthDir = Path.Combine(outDir, "truth");
        Directory.CreateDirectory(truthDir);
        var tempDir = Path.Combine(outDir, "_tmp");
        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        Directory.CreateDirectory(tempDir);

        var videoOut = Path.Combine(outDir, $"practice-{truth.SeedName}.mp4");
        Console.WriteLine($"Generating {truth.SeedName} -> {videoOut} ...");

        // 1. Render spoken "stop" wav using System.Speech
        var stopWav = Path.Combine(tempDir, "spoken_stop.wav");
        using (var synth = new SpeechSynthesizer())
        {
            synth.SetOutputToWaveFile(stopWav);
            synth.Rate = 0;
            synth.Speak("Stop. Stop right now.");
            synth.SetOutputToNull();
        }

        // 2. Render each phase raw segment
        var segFiles = new List<string>();
        int idx = 0;
        foreach (var phase in truth.Phases)
        {
            double dur = phase.EndSec - phase.StartSec;
            var segPath = Path.Combine(tempDir, $"seg_{idx:D2}_{phase.Name}.mkv");
            RenderPhaseSegment(ffmpegPath, phase, dur, segPath, tempDir);
            segFiles.Add(segPath);
            idx++;
        }

        // 3. Concat raw segments via concat demuxer
        var concatList = Path.Combine(tempDir, "concat.txt");
        File.WriteAllLines(concatList, segFiles.Select(f => $"file '{f.Replace("\\", "/").Replace("'", "'\\''")}'"));

        // 4. Overlay global telemetry:
        //    - 13-bit frame-index barcode (y=24..76, x=440..1480, 80px step, 72x52 blocks, LSB on left)
        //    - 4-digit human-readable 7-segment frame counter (x=36..240, y=20..84)
        //    - 4s sync flash (x=1760..1880, y=940..1040)
        //    + mix 4s 1kHz 100ms sync beeps and spoken "stop" at SpokenStopSec.
        var filters = new List<string>
        {
            "drawbox=x=420:y=16:w=1080:h=68:color=black@1.0:t=fill"
        };
        for (int bit = 0; bit < 13; bit++)
        {
            int bx = 440 + bit * 80;
            int pow2 = 1 << bit;
            filters.Add(
                $"drawbox=x={bx}:y=24:w=72:h=52:color=white@1.0:t=fill:enable='eq(mod(floor(n/{pow2}),2),1)'");
        }

        // 4-digit 7-segment human-readable frame counter at top-left (x=28..236, y=16..84)
        filters.Add("drawbox=x=24:y=16:w=220:h=68:color=black@0.85:t=fill");
        AppendSevenSegmentCounter(filters, startX: 36, startY: 24, digitW: 36, digitH: 52, gap: 14, digits: 4);

        // Synchronized white flash every 4.0s for 100ms (starting at t=4s)
        filters.Add(
            "drawbox=x=1760:y=940:w=120:h=100:color=white@1.0:t=fill:enable='gte(t,3.99)*lt(mod(t,4),0.10)'");

        if (isVfr)
        {
            filters.Add("setpts=PTS+0.004*sin(N*0.7)/TB");
        }

        string vf = string.Join(",", filters);

        int stopDelayMs = (int)Math.Round(truth.SpokenStopSec * 1000.0);
        int offsetDelayMs = (int)Math.Round(truth.AudioOffsetSec * 1000.0);
        string audioFilter =
            $"[0:a]aformat=sample_rates=48000:channel_layouts=stereo[prog];" +
            $"aevalsrc=exprs='if(gte(t,3.99)*lt(mod(t,4),0.10),0.35*sin(2*PI*1000*t),0)':s=48000:c=stereo:d={truth.DurationSec.ToString(CultureInfo.InvariantCulture)}[beeps];" +
            $"[1:a]aresample=48000,aformat=channel_layouts=stereo,volume=0.8,adelay={stopDelayMs}|{stopDelayMs}[stopsp];" +
            $"[prog][beeps][stopsp]amix=inputs=3:duration=first:normalize=0[amix0]";

        string finalAudioPad = "[amix0]";
        if (offsetDelayMs > 0)
        {
            audioFilter += $";[amix0]adelay={offsetDelayMs}|{offsetDelayMs},apad=whole_dur={(truth.DurationSec + truth.AudioOffsetSec).ToString(CultureInfo.InvariantCulture)}[aout]";
            finalAudioPad = "[aout]";
        }

        string fullFilterComplex = $"[0:v]{vf}[vout];{audioFilter}";

        var args = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-f", "concat", "-safe", "0", "-i", concatList,
            "-i", stopWav,
            "-filter_complex", fullFilterComplex,
            "-map", "[vout]",
            "-map", finalAudioPad,
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p",
            "-g", "30",
            "-c:a", "aac", "-b:a", "192k", "-ar", "48000", "-ac", "2",
            "-movflags", "+faststart"
        };

        if (isVfr)
        {
            args.AddRange(["-fps_mode", "vfr", "-video_track_timescale", "90000"]);
        }
        else
        {
            args.AddRange(["-r", "60", "-fps_mode", "cfr"]);
        }

        args.Add(videoOut);
        RunProcess(ffmpegPath, args);

        var truthJson = JsonSerializer.Serialize(truth, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(truthDir, "truth.json"), truthJson);

        var sha = ComputeSha256(videoOut);
        File.WriteAllText(Path.Combine(outDir, $"practice-{truth.SeedName}.sha256"), $"{sha}  practice-{truth.SeedName}.mp4\n");

        Directory.Delete(tempDir, true);
        Console.WriteLine($"  Done: {truth.SeedName} sha256={sha}");
    }

    private static void AppendSevenSegmentCounter(
        List<string> filters, int startX, int startY, int digitW, int digitH, int gap, int digits)
    {
        // Standard 7 segments: a(top), b(tr), c(br), d(bot), e(bl), f(tl), g(mid)
        // Digit masks for 0..9: bit 0=a .. bit 6=g
        int[] masks = [0x3F, 0x06, 0x5B, 0x4F, 0x66, 0x6D, 0x7D, 0x07, 0x7F, 0x6F];
        int thick = 6;
        int halfH = digitH / 2;

        for (int pos = 0; pos < digits; pos++)
        {
            int div = (int)Math.Pow(10, digits - 1 - pos);
            int x0 = startX + pos * (digitW + gap);
            string dExpr = $"mod(floor(n/{div}),10)";

            (int sx, int sy, int sw, int sh)[] segRects =
            [
                (x0, startY, digitW, thick),                              // a
                (x0 + digitW - thick, startY, thick, halfH),              // b
                (x0 + digitW - thick, startY + halfH, thick, halfH),      // c
                (x0, startY + digitH - thick, digitW, thick),             // d
                (x0, startY + halfH, thick, halfH),                       // e
                (x0, startY, thick, halfH),                               // f
                (x0, startY + halfH - thick / 2, digitW, thick)           // g
            ];

            for (int seg = 0; seg < 7; seg++)
            {
                var terms = new List<string>();
                for (int d = 0; d <= 9; d++)
                {
                    if ((masks[d] & (1 << seg)) != 0)
                        terms.Add($"eq({dExpr},{d})");
                }
                var (sx, sy, sw, sh) = segRects[seg];
                filters.Add($"drawbox=x={sx}:y={sy}:w={sw}:h={sh}:color=#45DDBD@1.0:t=fill:enable='{string.Join("+", terms)}'");
            }
        }
    }

    private static string RenderBannerPng(string text, string outPath)
    {
        using var bmp = new Bitmap(1200, 110, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.FromArgb(0, 0, 0, 0));
        if (!string.IsNullOrWhiteSpace(text))
        {
            using var bg = new SolidBrush(Color.FromArgb(190, 16, 23, 42));
            g.FillRectangle(bg, 40, 8, 1120, 94);
            using var font = new Font("Segoe UI", 46, FontStyle.Bold, GraphicsUnit.Pixel);
            using var brush = new SolidBrush(Color.White);
            var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(text, font, brush, new RectangleF(40, 8, 1120, 94), sf);
        }
        bmp.Save(outPath, ImageFormat.Png);
        return outPath;
    }

    private static void RenderPhaseSegment(
        string ffmpegPath,
        PhaseSpec phase,
        double durSec,
        string outFile,
        string tempDir)
    {
        string durStr = durSec.ToString("0.###", CultureInfo.InvariantCulture);
        var bannerPng = RenderBannerPng(phase.BannerText, Path.Combine(tempDir, $"banner_{phase.Name}.png"));

        if (phase.Pattern is "repeat3" or "repeat2")
        {
            int count = phase.Pattern == "repeat3" ? 3 : 2;
            double subDur = durSec / count;
            string subStr = subDur.ToString("0.######", CultureInfo.InvariantCulture);
            var unitPath = Path.Combine(tempDir, $"unit_{phase.Name}.mkv");
            string unitFc =
                $"[0:v][3:v]overlay=x='300+mod(t*280,1000)':y=420:eval=frame:shortest=1[v0];" +
                $"[v0][2:v]overlay=x=360:y=190[vout]";
            RunProcess(ffmpegPath,
            [
                "-y", "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", $"color=c={phase.BgColor}:s=1920x1080:r=60:d={subStr}",
                "-f", "lavfi", "-i", $"sine=frequency={phase.ToneHz}:sample_rate=48000:duration={subStr}",
                "-i", bannerPng,
                "-f", "lavfi", "-i", $"color=c={phase.AccentColor}:s=220x220:r=60:d={subStr}",
                "-filter_complex", unitFc,
                "-map", "[vout]", "-map", "1:a",
                "-af", "aformat=channel_layouts=stereo,volume=0.15",
                "-c:v", "libx264", "-preset", "ultrafast", "-crf", "12", "-pix_fmt", "yuv420p",
                "-c:a", "pcm_s16le",
                unitPath
            ]);
            var repList = Path.Combine(tempDir, $"rep_{phase.Name}.txt");
            File.WriteAllLines(repList, Enumerable.Repeat($"file '{unitPath.Replace("\\", "/")}'", count));
            RunProcess(ffmpegPath,
            [
                "-y", "-hide_banner", "-loglevel", "error",
                "-f", "concat", "-safe", "0", "-i", repList,
                "-c", "copy",
                "-t", durStr,
                outFile
            ]);
            return;
        }

        string audioSrc = phase.ToneHz > 0
            ? $"sine=frequency={phase.ToneHz}:sample_rate=48000:duration={durStr}"
            : $"anullsrc=r=48000:cl=stereo:d={durStr}";

        string af = phase.ToneHz > 0
            ? "aformat=channel_layouts=stereo,volume=0.18"
            : "aformat=channel_layouts=stereo";

        var segArgs = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", $"color=c={phase.BgColor}:s=1920x1080:r=60:d={durStr}",
            "-f", "lavfi", "-i", audioSrc,
            "-i", bannerPng
        };

        string fc;
        switch (phase.Pattern)
        {
            case "sweep_lr":
                segArgs.AddRange(["-f", "lavfi", "-i", $"color=c={phase.AccentColor}:s=240x240:r=60:d={durStr}"]);
                fc = "[0:v][3:v]overlay=x='200+mod(t*360,1200)':y=380:eval=frame:shortest=1[v0];[v0][2:v]overlay=x=360:y=190[vout]";
                break;
            case "jitter_split":
                segArgs.AddRange(["-f", "lavfi", "-i", $"color=c={phase.AccentColor}:s=280x240:r=60:d={durStr}"]);
                segArgs.AddRange(["-f", "lavfi", "-i", $"color=c=white:s=260x220:r=60:d={durStr}"]);
                fc = "[0:v][3:v]overlay=x='500+140*sin(t*14)':y='380+90*cos(t*17)':eval=frame:shortest=1[va];" +
                     "[va][4:v]overlay=x='980-140*sin(t*14)':y='420-80*cos(t*15)':eval=frame:shortest=1[v0];" +
                     "[v0][2:v]overlay=x=360:y=190[vout]";
                break;
            case "rise_blocks":
                segArgs.AddRange(["-f", "lavfi", "-i", $"color=c={phase.AccentColor}:s=220x220:r=60:d={durStr}"]);
                segArgs.AddRange(["-f", "lavfi", "-i", $"color=c=white:s=180x180:r=60:d={durStr}"]);
                fc = "[0:v][3:v]overlay=x='260+mod(t*420,1180)':y='660-mod(t*220,300)':eval=frame:shortest=1[va];" +
                     "[va][4:v]overlay=x='1360-mod(t*300,900)':y='360+140*sin(t*5)':eval=frame:shortest=1[v0];" +
                     "[v0][2:v]overlay=x=360:y=190[vout]";
                break;
            case "freeze":
                // Intentionally frozen static frame for freezedetect
                fc = $"[0:v]drawbox=x=760:y=380:w=400:h=300:color={phase.AccentColor}:t=fill[v0];[v0][2:v]overlay=x=360:y=190[vout]";
                break;
            case "assemble":
                segArgs.AddRange(["-f", "lavfi", "-i", $"color=c={phase.AccentColor}:s=240x240:r=60:d={durStr}"]);
                segArgs.AddRange(["-f", "lavfi", "-i", $"color=c=#FFA477:s=240x240:r=60:d={durStr}"]);
                fc = "[0:v][3:v]overlay=x='320+min(t*60,520)':y='420+80*sin(t*6)':eval=frame:shortest=1[va];" +
                     "[va][4:v]overlay=x='1360-min(t*60,520)':y='420-80*sin(t*6)':eval=frame:shortest=1[v0];" +
                     "[v0][2:v]overlay=x=360:y=190[vout]";
                break;
            case "stable_payoff":
                // Genuine low steady motion (not frozen!) representing a clean payoff reveal
                segArgs.AddRange(["-f", "lavfi", "-i", $"color=c=#10172A:s=140x140:r=60:d={durStr}"]);
                fc = $"[0:v]drawbox=x=660:y=360:w=600:h=340:color={phase.AccentColor}:t=fill[va];" +
                     "[va][3:v]overlay=x='680+mod(t*180,440)':y=460:eval=frame:shortest=1[v0];" +
                     "[v0][2:v]overlay=x=360:y=190[vout]";
                break;
            case "black":
                fc = "[0:v]null[vout]";
                break;
            default:
                fc = "[0:v]null[vout]";
                break;
        }

        segArgs.AddRange(
        [
            "-filter_complex", fc,
            "-map", "[vout]", "-map", "1:a",
            "-af", af,
            "-c:v", "libx264", "-preset", "ultrafast", "-crf", "12", "-pix_fmt", "yuv420p",
            "-c:a", "pcm_s16le",
            "-t", durStr,
            outFile
        ]);

        RunProcess(ffmpegPath, segArgs);
    }

    private static string? DiscoverFfmpeg()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Kdenlive", "bin", "ffmpeg.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "kdenlive", "bin", "ffmpeg.exe"),
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private static void RunProcess(string exe, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {exe}");
        string stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0)
        {
            throw new InvalidOperationException($"{Path.GetFileName(exe)} exited {p.ExitCode}: {stderr}");
        }
    }

    private static string ComputeSha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }
}
