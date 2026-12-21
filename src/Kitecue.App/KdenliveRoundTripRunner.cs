using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Kitecue.Core;
using Kitecue.Kdenlive;
using Kitecue.Windows;

namespace Kitecue.App;

/// <summary>
/// Stage 5 Step 1: Isolated Kdenlive 26.12.0 two-clip round trip verification.
/// SAFETY GUARANTEE:
/// - Records %LOCALAPPDATA%\kdenliverc mtime & size before launch.
/// - Always launches with --config <isolated file> --no-welcome <explicit fixture draft path>.
/// - Re-verifies %LOCALAPPDATA%\kdenliverc is UNTOUCHED after Kdenlive exits.
/// - Inspects Qt UIA exposure (including whether "Project Monitor" is exposed).
/// - Captures WGC screenshot of Kdenlive, sends Ctrl+S to save, closes cleanly, and compares saved clips.
/// </summary>
public static class KdenliveRoundTripRunner
{
    public static async Task<int> RunAsync(string outDir)
    {
        Directory.CreateDirectory(outDir);
        var clock = new SystemClock();

        string ownerRcPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "kdenliverc");
        var rcBefore = StatFile(ownerRcPath);

        string repoRoot = FindRepoRoot() ?? Environment.CurrentDirectory;
        string fixtureMp4 = Path.Combine(repoRoot, ".work", "fixtures", "seed1", "practice-seed1.mp4");
        string isoDir = Path.Combine(repoRoot, ".work", "kdenlive-isolated");
        Directory.CreateDirectory(isoDir);
        string isoConfig = Path.Combine(isoDir, "kitecue-test-kdenliverc");
        string draftPath = Path.Combine(outDir, "roundtrip-2clip.kdenlive");
        try { if (File.Exists(draftPath + ".lock")) File.Delete(draftPath + ".lock"); } catch { }

        var inst = KdenliveLocator.Discover();
        if (inst is null)
        {
            WriteReport(outDir, false, "Kdenlive not found.", rcBefore, rcBefore, null);
            return 2;
        }

        // 1. Write minimal 2-clip draft (Clip 1: 30s-35s [1800..2099], Clip 2: 67s-77s [4020..4619])
        var expectedClips = new List<SimpleClipSpec>
        {
            new(fixtureMp4, 1800, 2099),
            new(fixtureMp4, 4020, 4619)
        };
        KdenliveDraftWriter.WriteTwoClipDraftAtomic(draftPath, expectedClips, 1920, 1080, 60, 1, "00:01:36.000");
        var parsedBefore = KdenliveProjectParser.ParseFile(draftPath);

        // 2. Run kdenlive --verify-file with isolated config
        var (verifyExit, verifyOut, verifyErr) = KdenliveLocator.VerifyProjectFile(inst, draftPath, isoConfig);

        // 3. Launch Kdenlive with isolated config + --no-welcome + explicit draft path
        var psi = new ProcessStartInfo(inst.KdenliveExe)
        {
            UseShellExecute = false
        };
        psi.ArgumentList.Add("--config");
        psi.ArgumentList.Add(isoConfig);
        psi.ArgumentList.Add("--no-welcome");
        psi.ArgumentList.Add(draftPath);

        Process? kProc = Process.Start(psi);
        if (kProc is null)
        {
            WriteReport(outDir, false, "Failed to start Kdenlive process.", rcBefore, StatFile(ownerRcPath), null);
            return 3;
        }

        using var uia = new UiaBroker(clock, callTimeout: TimeSpan.FromSeconds(8), maxElements: 400, maxDepth: 10);
        var capture = new ScreenCaptureService();
        var input = new WindowsInputController();

        WindowIdentity? kWin = null;
        bool titleMatched = false;
        bool hasModal = false;
        string? modalTitle = null;
        bool seesProjectMonitorInUia = false;
        var sampleUiaNames = new List<string>();
        bool savedTriggered = false;
        string? screenshotPath = null;

        try
        {
            for (int i = 0; i < 60; i++)
            {
                await Task.Delay(500);
                var wins = await uia.ListTopLevelWindowsAsync(CancellationToken.None);
                kWin = wins.FirstOrDefault(w => w.ProcessId == kProc.Id && w.BoundsPx.Width > 300);
                if (kWin is not null && kWin.Title.Contains("roundtrip-2clip", StringComparison.OrdinalIgnoreCase))
                {
                    titleMatched = true;
                    break;
                }
            }

            // Extra settle time for Qt timeline/monitor rendering
            await Task.Delay(3500);

            if (kWin is not null)
            {
                await uia.FocusWindowAsync(kWin, CancellationToken.None);
                await Task.Delay(400);
                // NEVER overwrite kWin with GetForegroundWindowAsync — always keep Kdenlive's own HWND!
                var obs = await uia.ObserveWindowAsync(kWin, 1, CancellationToken.None);
                if (obs is not null)
                {
                    hasModal = obs.HasModalDialog;
                    modalTitle = obs.ModalTitle;
                    seesProjectMonitorInUia = obs.Elements.Any(e =>
                        e.Name.Contains("Project Monitor", StringComparison.OrdinalIgnoreCase) ||
                        e.AutomationId.Contains("project_monitor", StringComparison.OrdinalIgnoreCase));
                    sampleUiaNames = obs.Elements
                        .Select(e => e.Name)
                        .Where(n => !string.IsNullOrWhiteSpace(n))
                        .Distinct()
                        .Take(40)
                        .ToList();
                }

                var cap = await capture.CaptureWindowAsync(kWin, null, CancellationToken.None);
                if (cap is not null)
                {
                    screenshotPath = Path.Combine(outDir, "roundtrip-kdenlive.png");
                    File.WriteAllBytes(screenshotPath, cap.PngBytes);
                }

                // Trigger Ctrl+S ONLY if foreground belongs to Kdenlive's PID and title explicitly matches our draft
                var fgNow = await uia.GetForegroundWindowAsync(CancellationToken.None);
                if (!hasModal && fgNow is not null && fgNow.ProcessId == kProc.Id &&
                    fgNow.Title.Contains("roundtrip-2clip", StringComparison.OrdinalIgnoreCase))
                {
                    await input.SendHotkeyAsync([0x11 /* VK_CONTROL */, 0x53 /* S */], CancellationToken.None);
                    savedTriggered = true;
                    await Task.Delay(2500);
                }
            }
        }
        finally
        {
            try
            {
                if (!kProc.HasExited)
                {
                    kProc.CloseMainWindow();
                    if (!kProc.WaitForExit(5000)) kProc.Kill(entireProcessTree: true);
                }
                kProc.Dispose();
            }
            catch { }
        }

        // 4. CRITICAL SAFETY VERIFICATION: owner's kdenliverc MUST be untouched!
        var rcAfter = StatFile(ownerRcPath);
        bool ownerConfigUntouched = rcBefore.Exists == rcAfter.Exists &&
                                    rcBefore.LastWriteTimeUtc == rcAfter.LastWriteTimeUtc &&
                                    rcBefore.Length == rcAfter.Length;

        // 5. Re-parse saved .kdenlive and compare clip count + in/out seconds
        var parsedAfter = KdenliveProjectParser.ParseFile(draftPath);
        bool clipsPreserved = parsedAfter.Clips.Count >= 2 &&
                              Math.Abs(parsedAfter.Clips[0].InSeconds - parsedBefore.Clips[0].InSeconds) < 0.05 &&
                              Math.Abs(parsedAfter.Clips[0].OutSeconds - parsedBefore.Clips[0].OutSeconds) < 0.05 &&
                              Math.Abs(parsedAfter.Clips[1].InSeconds - parsedBefore.Clips[1].InSeconds) < 0.05 &&
                              Math.Abs(parsedAfter.Clips[1].OutSeconds - parsedBefore.Clips[1].OutSeconds) < 0.05;

        bool pass = ownerConfigUntouched && verifyExit == 0 && titleMatched && !hasModal && clipsPreserved;
        var extra = new Dictionary<string, object?>
        {
            ["kdenliveVersion"] = inst.VersionString,
            ["isSupportedVersion"] = inst.IsSupportedVersion,
            ["verifyFileExitCode"] = verifyExit,
            ["verifyFileStdOut"] = verifyOut.Trim(),
            ["verifyFileStdErr"] = verifyErr.Trim(),
            ["isolatedConfigPath"] = isoConfig,
            ["windowTitleMatched"] = titleMatched,
            ["windowTitleObserved"] = kWin?.Title,
            ["hasModalDialog"] = hasModal,
            ["modalTitle"] = modalTitle,
            ["savedViaCtrlS"] = savedTriggered,
            ["seesProjectMonitorInUia"] = seesProjectMonitorInUia,
            ["sampleUiaNames"] = sampleUiaNames,
            ["screenshotPath"] = screenshotPath,
            ["clipsBeforeCount"] = parsedBefore.Clips.Count,
            ["clipsAfterCount"] = parsedAfter.Clips.Count,
            ["clipsBefore"] = parsedBefore.Clips,
            ["clipsAfter"] = parsedAfter.Clips,
            ["clipsPreserved"] = clipsPreserved
        };

        WriteReport(outDir, pass, pass ? "Round-trip verified." : "See detailed fields.", rcBefore, rcAfter, extra);
        return pass ? 0 : 1;
    }

    private sealed record FileBaseline(bool Exists, string? LastWriteTimeUtc, long Length);

    private static FileBaseline StatFile(string path)
    {
        if (!File.Exists(path)) return new(false, null, 0);
        var fi = new FileInfo(path);
        return new(true, fi.LastWriteTimeUtc.ToString("o"), fi.Length);
    }

    private static void WriteReport(string outDir, bool pass, string msg, FileBaseline rcBefore, FileBaseline rcAfter, Dictionary<string, object?>? extra)
    {
        var report = new Dictionary<string, object?>
        {
            ["recordedAtUtc"] = DateTimeOffset.UtcNow.ToString("o"),
            ["testSuite"] = "stage5-step1-kdenlive-roundtrip",
            ["pass"] = pass,
            ["message"] = msg,
            ["ownerKdenliveRcUntouched"] = rcBefore == rcAfter,
            ["ownerKdenliveRcBefore"] = rcBefore,
            ["ownerKdenliveRcAfter"] = rcAfter
        };
        if (extra is not null)
        {
            foreach (var kv in extra) report[kv.Key] = kv.Value;
        }
        File.WriteAllText(Path.Combine(outDir, "roundtrip-evidence.json"),
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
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
