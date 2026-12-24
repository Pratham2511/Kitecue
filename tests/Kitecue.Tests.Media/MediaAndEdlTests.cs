using System.Text.Json;
using Kitecue.Core;
using Kitecue.Kdenlive;
using Kitecue.Media;
using Xunit;

namespace Kitecue.Tests.Media;

public sealed class MediaAndEdlTests
{
    private sealed record TruthPhase(string Name, double StartSec, double EndSec);
    private sealed record TruthFile(string SeedName, double DurationSec, bool IsVfr, double AudioOffsetSec, List<TruthPhase> Phases);

    [Theory]
    [InlineData("seed1")]
    [InlineData("seed2")]
    [InlineData("vfr")]
    public void FullMediaPipeline_ProducesValid1800FrameEdl_PreservesSourceHash_AndHonorsTruth(string seedName)
    {
        var inst = KdenliveLocator.Discover();
        Assert.NotNull(inst);

        string repoRoot = FindRepoRoot();
        string mp4 = Path.Combine(repoRoot, ".work", "fixtures", seedName, $"practice-{seedName}.mp4");
        string truthPath = Path.Combine(repoRoot, ".work", "fixtures", seedName, "truth", "truth.json");
        Assert.True(File.Exists(mp4), $"Missing fixture {mp4}");

        string hashBefore = KdenliveShortDraftBuilder.ComputeFileSha256(mp4);

        var analysis = MediaAnalyzer.Analyze(inst!.FfmpegExe, inst.FfprobeExe, mp4, TestContext.Current.CancellationToken);
        Assert.Equal(1920, analysis.Probe.Width);
        Assert.Equal(1080, analysis.Probe.Height);
        Assert.True(analysis.BlackRanges.Count >= 1, "Expected blackdetect to catch trailing black phase.");
        Assert.True(analysis.FreezeRanges.Count >= 1, "Expected freezedetect to catch frozen phase.");

        var edl = StorySelector.SelectThirtySecondShort(
            analysis, skipBeforeSec: 30.0, targetDurationSec: 30,
            titleLine1: "Practice Repair", titleLine2: "30-Second Short");

        Assert.Equal(1800, edl.TotalOutputFrames);
        var val = EdlValidator.Validate(edl, analysis.Probe, forbiddenBeforeSec: 30.0, requiredOutputFrames: 1800,
            blackRanges: analysis.BlackRanges, freezeRanges: analysis.FreezeRanges);
        Assert.True(val.IsValid, string.Join("; ", val.Errors));

        // Verify against isolated truth.json (strictly inside tests/ — NEVER in src/)
        var truth = JsonSerializer.Deserialize<TruthFile>(File.ReadAllText(truthPath))!;
        var blackTruth = truth.Phases.First(p => p.Name == "black");
        var freezeTruth = truth.Phases.First(p => p.Name == "freeze");
        var revealTruth = truth.Phases.First(p => p.Name == "reveal");
        double srcFps = analysis.Probe.AvgFrameRate.ToDouble();

        foreach (var seg in edl.Segments)
        {
            double s = seg.InFrameExclusiveStart / srcFps;
            double e = seg.OutFrameExclusive / srcFps;
            Assert.True(s >= 30.0 - 0.1, $"Segment {s:0.0}..{e:0.0} enters forbidden 0-30s.");
            Assert.False(s < blackTruth.EndSec && e > blackTruth.StartSec, $"Segment overlaps black {blackTruth.StartSec}..{blackTruth.EndSec}");
            Assert.False(s < freezeTruth.EndSec && e > freezeTruth.StartSec, $"Segment overlaps freeze {freezeTruth.StartSec}..{freezeTruth.EndSec}");
        }

        // Last segment must contain >= 2.0 s of payoff reveal
        var lastSeg = edl.Segments[^1];
        double lastStart = lastSeg.InFrameExclusiveStart / srcFps;
        double lastEnd = lastSeg.OutFrameExclusive / srcFps;
        double payoffOverlap = Math.Min(lastEnd, revealTruth.EndSec) - Math.Max(lastStart, revealTruth.StartSec);
        Assert.True(payoffOverlap >= 2.0, $"Expected >= 2.0s reveal payoff, got {payoffOverlap:0.00}s.");

        // Confirm source media SHA-256 untouched!
        string hashAfter = KdenliveShortDraftBuilder.ComputeFileSha256(mp4);
        Assert.Equal(hashBefore, hashAfter);
    }

    [Fact]
    public async Task TitleOnlyRevision_Undo_InterruptedWriteRecovery_FontCheck_AndBlockExportGate()
    {
        var inst = KdenliveLocator.Discover();
        Assert.NotNull(inst);

        string repoRoot = FindRepoRoot();
        string mp4 = Path.Combine(repoRoot, ".work", "fixtures", "seed1", "practice-seed1.mp4");
        string tmpDir = Path.Combine(repoRoot, ".work", "test-drafts-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);

        try
        {
            var probe = MediaProbe.Probe(inst!.FfprobeExe, mp4);
            var edlV1 = new EditDecisionList(
                "edl-rev-test", 1, 1080, 1920, new Rational64(60, 1), true, true,
                [
                    new EdlClipSegment("chain0", mp4, 1800, 2100, 0, new Rational64(1, 1), true, 0, "fit", "broken", "30-35"),
                    new EdlClipSegment("chain0", mp4, 4020, 5520, 300, new Rational64(1, 1), true, 0, "fit", "repair+reveal", "67-92")
                ],
                new EdlTitleSpec("Quick Repair", "Watch Now", "Segoe UI", 0, 300),
                "unit test");

            string v1Path = Path.Combine(tmpDir, "draft-v1.kdenlive");
            KdenliveShortDraftBuilder.WritePortraitShortDraftAtomic(v1Path, edlV1, probe.TotalEstimatedFrames);
            string v1HashBefore = KdenliveShortDraftBuilder.ComputeFileSha256(v1Path);

            // Title-only revision preserves ALL cuts, timing, and audio
            var edlV2 = KdenliveShortDraftBuilder.ApplyTitleOnlyRevision(edlV1, "Jason's Roof", "Fixed Fast");
            Assert.Equal(edlV1.Segments.Count, edlV2.Segments.Count);
            Assert.Equal(edlV1.TotalOutputFrames, edlV2.TotalOutputFrames);
            for (int i = 0; i < edlV1.Segments.Count; i++)
                Assert.Equal(edlV1.Segments[i], edlV2.Segments[i]);

            string v2Path = Path.Combine(tmpDir, "draft-v2.kdenlive");
            KdenliveShortDraftBuilder.WritePortraitShortDraftAtomic(v2Path, edlV2, probe.TotalEstimatedFrames);
            var p1 = KdenliveProjectParser.ParseFile(v1Path);
            var p2 = KdenliveProjectParser.ParseFile(v2Path);
            Assert.Equal(p1.Clips.Count, p2.Clips.Count);
            for (int i = 0; i < p1.Clips.Count; i++)
            {
                Assert.Equal(p1.Clips[i].InRaw, p2.Clips[i].InRaw);
                Assert.Equal(p1.Clips[i].OutRaw, p2.Clips[i].OutRaw);
            }
            // Verify xmldata unescapes cleanly back to Kdenlive title XML with Jason's Roof
            var v2Xml = System.Xml.Linq.XDocument.Load(v2Path);
            var xmldata = v2Xml.Descendants("property")
                .FirstOrDefault(p => p.Attribute("name")?.Value == "xmldata")?.Value ?? "";
            Assert.Contains("Jason&apos;s Roof", xmldata);

            // Interrupted write between stage and commit leaves v1 100% intact!
            Assert.Throws<IOException>(() =>
                KdenliveShortDraftBuilder.WritePortraitShortDraftAtomic(v1Path, edlV2, probe.TotalEstimatedFrames,
                    injectInterruptedWriteBeforeCommit: () => { }));
            Assert.Equal(v1HashBefore, KdenliveShortDraftBuilder.ComputeFileSha256(v1Path));

            // Font availability check: Segoe UI installed, Pricedown Black honestly checked
            var segoe = KdenliveShortDraftBuilder.CheckFontInstalled("Segoe UI");
            Assert.True(segoe.IsAvailable);
            var pricedown = KdenliveShortDraftBuilder.CheckFontInstalled("Pricedown Black");
            Assert.NotNull(pricedown.Message); // Either available or clearly marked Unavailable

            // Export gate MUST refuse when BlockExport is active
            var clock = new FakeClock();
            var reducer = new SessionReducer(clock);
            reducer.AddConstraint(SessionConstraints.BlockExport);
            var blocked = await KdenliveShortDraftBuilder.ExportSyntheticFixtureAsync(
                inst, v2Path, Path.Combine(tmpDir, "out.mp4"), reducer, hasFreshConfirmation: true, TestContext.Current.CancellationToken);
            Assert.False(blocked.Exported);
            Assert.Contains("Blocked", blocked.Message);
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    [Fact]
    public async Task VideoTrimmer_TrimsAccuratelyWithoutOverwriting_VerifiesDuration_AndRejectsInvalidInputs()
    {
        var inst = KdenliveLocator.Discover(probeVersion: false);
        Assert.NotNull(inst);
        string srcFixture = Path.Combine(FindRepoRoot(), ".work", "fixtures", "seed1", "practice-seed1.mp4");
        Assert.True(File.Exists(srcFixture), $"Missing fixture {srcFixture}");

        string tmpDir = Path.Combine(Path.GetTempPath(), "kitecue_trim_test_" + Guid.NewGuid().ToString("N")[..8]);
        string dirA = Path.Combine(tmpDir, "Videos");
        string dirB = Path.Combine(tmpDir, "Downloads");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        try
        {
            string copyA = Path.Combine(dirA, "clip-alpha.mp4");
            File.Copy(srcFixture, copyA);
            byte[] beforeBytes = File.ReadAllBytes(copyA);

            // 1. Real FFmpeg trim using bare filename found uniquely in search dirs
            var ok = await VideoTrimmer.TrimAsync(
                inst!.FfmpegExe, inst.FfprobeExe,
                "clip-alpha.mp4", "2", "5.5",
                timeoutMs: 120_000,
                ct: TestContext.Current.CancellationToken,
                searchDirectories: [dirA, dirB]);

            Assert.True(ok.Succeeded, ok.Message);
            Assert.True(ok.Verified, ok.Message);
            Assert.False(ok.NeedsClarification);
            Assert.NotNull(ok.OutputPath);
            Assert.NotEqual(copyA, ok.OutputPath);
            Assert.StartsWith(Path.Combine(dirA, "clip-alpha-trimmed-"), ok.OutputPath);
            Assert.EndsWith(".mp4", ok.OutputPath);
            Assert.True(File.Exists(ok.OutputPath));
            Assert.InRange(Math.Abs(ok.ActualDurationSec - 3.5), 0.0, 0.5);
            // Source was NEVER overwritten
            Assert.Equal(beforeBytes, File.ReadAllBytes(copyA));

            // 2. Ambiguous bare filename in two search dirs -> NeedsClarification
            File.Copy(srcFixture, Path.Combine(dirB, "clip-alpha.mp4"));
            var ambig = await VideoTrimmer.TrimAsync(
                inst.FfmpegExe, inst.FfprobeExe,
                "clip-alpha.mp4", "0", "2",
                timeoutMs: 30_000,
                ct: TestContext.Current.CancellationToken,
                searchDirectories: [dirA, dirB]);
            Assert.False(ambig.Succeeded);
            Assert.True(ambig.NeedsClarification);

            // 3. Non-video extension rejected
            string txtFile = Path.Combine(dirA, "notes.txt");
            File.WriteAllText(txtFile, "not a video");
            var badExt = await VideoTrimmer.TrimAsync(
                inst.FfmpegExe, inst.FfprobeExe,
                txtFile, "0", "2",
                timeoutMs: 30_000,
                ct: TestContext.Current.CancellationToken);
            Assert.False(badExt.Succeeded);
            Assert.False(badExt.NeedsClarification);

            // 4. Invalid times (end <= start) rejected
            var badTime = await VideoTrimmer.TrimAsync(
                inst.FfmpegExe, inst.FfprobeExe,
                copyA, "5", "2",
                timeoutMs: 30_000,
                ct: TestContext.Current.CancellationToken);
            Assert.False(badTime.Succeeded);
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Kitecue.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repo root.");
    }
}
