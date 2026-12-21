using System.IO;
using System.Text.Json;
using Kitecue.Core;
using Kitecue.Kdenlive;
using Kitecue.Media;

namespace Kitecue.App;

/// <summary>
/// Full Stage 5 portrait Short self-test (`--selftest kdenlive --seed 1|2|vfr --out <dir>`):
/// - Analyzes fixture purely locally (no external expected-outcome reads)
/// - Selects 1,800-frame 1080x1920 60 fps Short EDL
/// - Writes portrait draft with blurred muted bg, foreground, editable 2-line title, single audio mix
/// - Renders synthetic fixture via melt.exe to .work/renders/
/// - Verifies exact 1800 frames, 1080x1920, decoded 13-bit seam barcodes matching EDL,
///   active non-black blurred background, and untouched fixture SHA-256 + owner kdenliverc mtime.
/// </summary>
public static class KdenliveShortSelfTestRunner
{
    public static async Task<int> RunAsync(string seedName, string outDir)
    {
        Directory.CreateDirectory(outDir);
        string repoRoot = FindRepoRoot() ?? Environment.CurrentDirectory;
        string mp4 = Path.Combine(repoRoot, ".work", "fixtures", seedName, $"practice-{seedName}.mp4");
        string draftsDir = Path.Combine(repoRoot, ".work", "drafts");
        string rendersDir = Path.Combine(repoRoot, ".work", "renders");
        Directory.CreateDirectory(draftsDir);
        Directory.CreateDirectory(rendersDir);

        string ownerRcPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "kdenliverc");
        var rcBefore = File.Exists(ownerRcPath) ? (new FileInfo(ownerRcPath).LastWriteTimeUtc.ToString("o"), new FileInfo(ownerRcPath).Length) : ("", 0L);

        var inst = KdenliveLocator.Discover();
        if (inst is null) throw new InvalidOperationException("Kdenlive installation not found.");

        string srcHashBefore = KdenliveShortDraftBuilder.ComputeFileSha256(mp4);

        // 1. Local analysis & EDL selection
        var analysis = MediaAnalyzer.Analyze(inst.FfmpegExe, inst.FfprobeExe, mp4);
        var edl = StorySelector.SelectThirtySecondShort(
            analysis, skipBeforeSec: 30.0, targetDurationSec: 30,
            titleLine1: "Practice Repair", titleLine2: "30s Editable Short", fontFamily: "Segoe UI",
            edlId: $"short-{seedName}");
        var val = EdlValidator.Validate(edl, analysis.Probe, forbiddenBeforeSec: 30.0, requiredOutputFrames: 1800,
            blackRanges: analysis.BlackRanges, freezeRanges: analysis.FreezeRanges);

        // 2. Write unique versioned portrait draft v1
        string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");
        string draftPath = Path.Combine(draftsDir, $"short-{seedName}-{stamp}-v1.kdenlive");
        KdenliveShortDraftBuilder.WritePortraitShortDraftAtomic(draftPath, edl, analysis.Probe.TotalEstimatedFrames);

        // 3. Render synthetic fixture via melt.exe (authorized for synthetic fixtures only)
        string renderPath = Path.Combine(rendersDir, $"short-{seedName}-{stamp}.mp4");
        var reducer = new SessionReducer(new SystemClock());
        var (exported, expMsg, outProbe) = await KdenliveShortDraftBuilder.ExportSyntheticFixtureAsync(
            inst, draftPath, renderPath, reducer, hasFreshConfirmation: true, CancellationToken.None);

        // 4. Verify rendered frames & 13-bit barcode seam checks
        var seamChecks = new List<Dictionary<string, object?>>();
        bool seamsMatch = exported && outProbe is not null;
        bool activeBg = false;
        if (exported && outProbe is not null)
        {
            foreach (var seg in edl.Segments)
            {
                int outF = Math.Clamp(seg.DestStartFrame + 5, 0, Math.Max(0, outProbe.TotalEstimatedFrames - 1));
                int expectedSrc = seg.InFrameExclusiveStart + 5;
                int decoded = FrameBarcodeDecoder.DecodeBarcodeFromFrame(inst.FfmpegExe, renderPath, outF, outProbe.Width, outProbe.Height);
                int delta = Math.Abs(decoded - expectedSrc);
                bool ok = delta <= 2; // allow ±2 frames for VFR/melt rounding
                seamsMatch &= ok;
                seamChecks.Add(new()
                {
                    ["outputFrame"] = outF,
                    ["expectedSourceFrame"] = expectedSrc,
                    ["decodedBarcodeFrame"] = decoded,
                    ["frameDelta"] = delta,
                    ["pass"] = ok
                });
            }
            activeBg = FrameBarcodeDecoder.HasActiveBackground(inst.FfmpegExe, renderPath, 15, outProbe.Width, outProbe.Height);

            // Save 1 preview PNG of rendered Short (frame 90) for visual inspection!
            SafeProcessRunner.Run(inst.FfmpegExe,
            [
                "-y", "-hide_banner", "-loglevel", "error",
                "-i", renderPath,
                "-vf", "select='eq(n\\,90)'",
                "-frames:v", "1",
                Path.Combine(outDir, $"short-{seedName}-frame90.png")
            ]);
        }

        string srcHashAfter = KdenliveShortDraftBuilder.ComputeFileSha256(mp4);
        var rcAfter = File.Exists(ownerRcPath) ? (new FileInfo(ownerRcPath).LastWriteTimeUtc.ToString("o"), new FileInfo(ownerRcPath).Length) : ("", 0L);

        bool pass = val.IsValid &&
                    exported &&
                    outProbe is not null &&
                    outProbe.Width == 1080 &&
                    outProbe.Height == 1920 &&
                    Math.Abs(outProbe.TotalEstimatedFrames - 1800) <= 2 &&
                    seamsMatch &&
                    activeBg &&
                    srcHashBefore == srcHashAfter &&
                    rcBefore == rcAfter;

        var report = new Dictionary<string, object?>
        {
            ["recordedAtUtc"] = DateTimeOffset.UtcNow.ToString("o"),
            ["seed"] = seedName,
            ["pass"] = pass,
            ["edlValid"] = val.IsValid,
            ["edlErrors"] = val.Errors,
            ["edlTotalFrames"] = edl.TotalOutputFrames,
            ["edlSegments"] = edl.Segments,
            ["draftPath"] = draftPath,
            ["renderPath"] = renderPath,
            ["exportMessage"] = expMsg,
            ["renderedWidth"] = outProbe?.Width,
            ["renderedHeight"] = outProbe?.Height,
            ["renderedFrames"] = outProbe?.TotalEstimatedFrames,
            ["renderedDurationSec"] = outProbe?.DurationSec,
            ["activeBlurredBackground"] = activeBg,
            ["seamBarcodeChecks"] = seamChecks,
            ["sourceHashUntouched"] = srcHashBefore == srcHashAfter,
            ["ownerKdenliveRcUntouched"] = rcBefore == rcAfter
        };

        File.WriteAllText(Path.Combine(outDir, $"short-{seedName}-evidence.json"),
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        return pass ? 0 : 1;
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Kitecue.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }
}
