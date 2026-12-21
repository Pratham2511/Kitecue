using System.Diagnostics;
using System.IO;
using System.Speech.Synthesis;
using System.Text.Json;
using Kitecue.Audio;
using Kitecue.Core;
using Kitecue.Windows;

namespace Kitecue.App;

/// <summary>
/// Stage 2 real-UI vertical slice self-test harness (`Kitecue.exe --selftest slice --out <dir>`).
/// Launches `Kitecue.exe --practice` as a real separate process, binds it via UIA,
/// tests self-capture overlay exclusion, Show -> Click it -> Type hello -> Moving-target staleness
/// -> Modal blocking -> Password protection -> Stop + latency -> Offline speech replay (VAD + Whisper)
/// -> Real WASAPI 2s device smoke test.
/// </summary>
public static class SliceSelfTestRunner
{
    public static async Task<int> RunAsync(string outDir)
    {
        Directory.CreateDirectory(outDir);
        var clock = new SystemClock();
        var results = new Dictionary<string, object?>
        {
            ["recordedAtUtc"] = clock.UtcNow.ToString("o"),
            ["testSuite"] = "stage2-vertical-slice"
        };

        var checks = new List<Dictionary<string, object?>>();
        bool allPassed = true;
        Process? practiceProc = null;

        using var uia = new UiaBroker(clock);
        var capture = new ScreenCaptureService();
        var input = new WindowsInputController();
        var launcher = new AppDiscoveryLauncher();
        using var overlay = new OverlayManager(() => Array.Empty<RectD>());
        var reducer = new SessionReducer(clock);
        var policy = new AuthorityPolicy();
        await using var executor = new EffectExecutor(reducer, policy, uia, input, overlay, clock, MonitorHelpers.GetMonitors);
        await using var controller = new AssistantController(reducer, policy, executor, uia, capture, launcher, overlay, clock);

        try
        {
            // 0. Overlay WDA_EXCLUDEFROMCAPTURE self-capture test
            var monitors = MonitorHelpers.GetMonitors();
            var primary = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.First();
            overlay.SetSelfCaptureProbe(true, 255, 0, 255);
            await Task.Delay(250);
            var monCap = await capture.CaptureMonitorAsync(primary, CancellationToken.None);
            overlay.SetSelfCaptureProbe(false);
            int markerHits = monCap is not null ? ScreenCaptureService.CountMarkerColorPixels(monCap.PngBytes, 255, 0, 255) : -1;
            bool exclPass = overlay.AllExcludedFromCapture && markerHits == 0;
            checks.Add(new()
            {
                ["name"] = "overlay_exclude_from_capture",
                ["pass"] = exclPass,
                ["wdaApplied"] = overlay.AllExcludedFromCapture,
                ["markerColorPixelsSeen"] = markerHits
            });
            allPassed &= exclPass;

            // 1. Launch PracticeWindow as a real separate process
            string exePath = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot determine executable path.");
            practiceProc = Process.Start(new ProcessStartInfo(exePath, "--practice") { UseShellExecute = false })
                           ?? throw new InvalidOperationException("Failed to start practice window process.");

            WindowIdentity? practiceWin = null;
            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(150);
                var wins = await uia.ListTopLevelWindowsAsync(CancellationToken.None);
                practiceWin = wins.FirstOrDefault(w => w.ProcessId == practiceProc.Id && w.Title.Contains("Kitecue Practice", StringComparison.Ordinal));
                if (practiceWin is not null) break;
            }
            if (practiceWin is null) throw new TimeoutException("Practice window did not appear.");

            await uia.FocusWindowAsync(practiceWin, CancellationToken.None);
            await Task.Delay(200);
            practiceWin = await uia.GetForegroundWindowAsync(CancellationToken.None) ?? practiceWin;
            reducer.BindWindow(practiceWin);
            policy.AllowRoutineForSessionApps(practiceWin.ProcessName);

            // Capture baseline practice window with WGC
            var capBefore = await capture.CaptureWindowAsync(practiceWin, null, CancellationToken.None);
            if (capBefore is not null)
            {
                File.WriteAllBytes(Path.Combine(outDir, "01-practice-before.png"), capBefore.PngBytes);
            }
            string? countBefore = await uia.ReadElementValueOrNameAsync(practiceWin, "LblBluePrimaryCount", CancellationToken.None);

            // 2. Typed "Show the blue button" (point-only; MUST NOT increment counter)
            var tShow = await controller.HandleUserCommandAsync("Show the blue button", CancellationToken.None);
            await Task.Delay(350);
            string? countAfterShow = await uia.ReadElementValueOrNameAsync(practiceWin, "LblBluePrimaryCount", CancellationToken.None);
            var capShow = await capture.CaptureWindowAsync(practiceWin, null, CancellationToken.None);
            if (capShow is not null)
            {
                File.WriteAllBytes(Path.Combine(outDir, "02-practice-after-show.png"), capShow.PngBytes);
            }
            // Capture cropped desktop region WITH overlay temporarily visible for visual placement verification
            overlay.SetCaptureExclusionForVisualProof(false);
            await Task.Delay(120);
            var desktopWithOverlay = await capture.CaptureMonitorAsync(primary, CancellationToken.None);
            overlay.SetCaptureExclusionForVisualProof(true);
            if (desktopWithOverlay is not null)
            {
                SaveCroppedRegionPng(desktopWithOverlay.PngBytes, primary.BoundsPx, practiceWin.BoundsPx,
                    Path.Combine(outDir, "02b-overlay-placement.png"));
            }
            bool showPass = tShow.Succeeded && countBefore == "0" && countAfterShow == "0" && reducer.ResolveAnaphoricTarget()?.Element.AutomationId == "BtnBluePrimary";
            checks.Add(new()
            {
                ["name"] = "typed_show_blue_button",
                ["pass"] = showPass,
                ["reply"] = tShow.ReplyText,
                ["countBefore"] = countBefore,
                ["countAfterShow"] = countAfterShow,
                ["captureMethod"] = capShow?.Method
            });
            allPassed &= showPass;

            // 3. Typed "Click it" (resolves last verified target -> invokes Blue button -> verifies counter == 1)
            var tClick = await controller.HandleUserCommandAsync("Click it", CancellationToken.None);
            await Task.Delay(150);
            string? countAfterClick = await uia.ReadElementValueOrNameAsync(practiceWin, "LblBluePrimaryCount", CancellationToken.None);
            bool clickPass = tClick.Succeeded && tClick.Effect?.Verified == true && countAfterClick == "1";
            checks.Add(new()
            {
                ["name"] = "typed_click_it",
                ["pass"] = clickPass,
                ["reply"] = tClick.ReplyText,
                ["counterReadback"] = countAfterClick,
                ["elapsedMs"] = tClick.Effect?.Elapsed.TotalMilliseconds
            });
            allPassed &= clickPass;

            // 4. Typed "Type hello" (writes into Practice text input -> verifies field value == "hello")
            var tType = await controller.HandleUserCommandAsync("Type hello", CancellationToken.None);
            await Task.Delay(150);
            string? textAfterType = await uia.ReadElementValueOrNameAsync(practiceWin, "TxtPracticeInput", CancellationToken.None);
            var capAfterType = await capture.CaptureWindowAsync(practiceWin, null, CancellationToken.None);
            if (capAfterType is not null)
            {
                File.WriteAllBytes(Path.Combine(outDir, "03-practice-after-click-and-type.png"), capAfterType.PngBytes);
            }
            bool typePass = tType.Succeeded && tType.Effect?.Verified == true && textAfterType == "hello";
            checks.Add(new()
            {
                ["name"] = "typed_type_hello",
                ["pass"] = typePass,
                ["reply"] = tType.ReplyText,
                ["fieldReadback"] = textAfterType,
                ["elapsedMs"] = tType.Effect?.Elapsed.TotalMilliseconds
            });
            allPassed &= typePass;

            // 5. Password field protection test (attempt SetValue on PasswordBox -> MUST be blocked by policy!)
            var obsPwd = await uia.ObserveWindowAsync(practiceWin, reducer.NextObservationId(), CancellationToken.None);
            var pwdEl = obsPwd?.Elements.FirstOrDefault(e => e.AutomationId == "PwdPracticeSecret" || e.IsPassword);
            bool pwdBlocked = false;
            if (pwdEl is not null)
            {
                var snapNow = reducer.GetSnapshot();
                var pwdAction = new ActionRecord(
                    snapNow.ActiveTaskId, snapNow.TaskRevision, obsPwd!.ObservationId, reducer.NextActionId(),
                    ActionOp.SetValue, practiceWin.ProcessName, pwdEl.ElementId, "secret123", null,
                    new ActionPreconditions(), new ActionExpectation("value"));
                var pwdEff = await executor.EnqueueAsync(new EffectRequest(snapNow.Generation, snapNow.TaskRevision, pwdAction, practiceWin, pwdEl));
                pwdBlocked = pwdEff.BlockedByPolicy && !pwdEff.Executed;
            }
            checks.Add(new()
            {
                ["name"] = "password_field_blocked",
                ["pass"] = pwdBlocked,
                ["passwordElementFound"] = pwdEl is not null,
                ["passwordValueRedacted"] = pwdEl?.Value is null
            });
            allPassed &= pwdBlocked;

            // 6. Moving target staleness test: observe BtnMovingTarget, jump it via BtnJumpNow, then attempt stale invoke -> MUST discard!
            var obsMove = await uia.ObserveWindowAsync(practiceWin, reducer.NextObservationId(), CancellationToken.None);
            var movingEl = obsMove?.Elements.FirstOrDefault(e => e.AutomationId == "BtnMovingTarget");
            var jumpEl = obsMove?.Elements.FirstOrDefault(e => e.AutomationId == "BtnJumpNow");
            bool staleDiscarded = false;
            string? movingCountAfter = null;
            if (movingEl is not null && jumpEl is not null)
            {
                await uia.InvokeAsync(practiceWin, jumpEl, CancellationToken.None);
                await Task.Delay(200);
                var snapNow = reducer.GetSnapshot();
                var staleAction = new ActionRecord(
                    snapNow.ActiveTaskId, snapNow.TaskRevision, obsMove!.ObservationId, reducer.NextActionId(),
                    ActionOp.Invoke, practiceWin.ProcessName, movingEl.ElementId, null, null,
                    new ActionPreconditions(), new ActionExpectation("counter_increment", "LblMovingTargetCount", "1"));
                var staleEff = await executor.EnqueueAsync(new EffectRequest(snapNow.Generation, snapNow.TaskRevision, staleAction, practiceWin, movingEl));
                movingCountAfter = await uia.ReadElementValueOrNameAsync(practiceWin, "LblMovingTargetCount", CancellationToken.None);
                staleDiscarded = staleEff.DiscardedAsStale && !staleEff.Executed && movingCountAfter == "0";
            }
            checks.Add(new()
            {
                ["name"] = "moving_target_stale_discarded",
                ["pass"] = staleDiscarded,
                ["movingCountAfterStaleAttempt"] = movingCountAfter
            });
            allPassed &= staleDiscarded;

            // 7. Modal popup precondition test: trigger modal, try invoking Blue button -> MUST discard due to modal!
            var obsModalPre = await uia.ObserveWindowAsync(practiceWin, reducer.NextObservationId(), CancellationToken.None);
            var openModalBtn = obsModalPre?.Elements.FirstOrDefault(e => e.AutomationId == "BtnOpenModal");
            var blueBtnEl = obsModalPre?.Elements.FirstOrDefault(e => e.AutomationId == "BtnBluePrimary");
            bool modalBlocked = false;
            if (openModalBtn is not null && blueBtnEl is not null)
            {
                _ = Task.Run(() => uia.InvokeAsync(practiceWin, openModalBtn, CancellationToken.None));
                await Task.Delay(400);
                var snapNow = reducer.GetSnapshot();
                var underModalAction = new ActionRecord(
                    snapNow.ActiveTaskId, snapNow.TaskRevision, obsModalPre!.ObservationId, reducer.NextActionId(),
                    ActionOp.Invoke, practiceWin.ProcessName, blueBtnEl.ElementId, null, null,
                    new ActionPreconditions(Enabled: true, Modal: "none"), new ActionExpectation("counter_increment"));
                var modalEff = await executor.EnqueueAsync(new EffectRequest(snapNow.Generation, snapNow.TaskRevision, underModalAction, practiceWin, blueBtnEl));
                modalBlocked = modalEff.DiscardedAsStale && !modalEff.Executed;
                // Close modal cleanly via UIA
                var obsWithModal = await uia.ObserveWindowAsync(practiceWin, reducer.NextObservationId(), CancellationToken.None);
                var closeModalBtn = obsWithModal?.Elements.FirstOrDefault(e => e.AutomationId == "BtnCloseModal" || e.Name == "Close modal");
                if (closeModalBtn is not null)
                {
                    await uia.InvokeAsync(practiceWin, closeModalBtn, CancellationToken.None);
                    await Task.Delay(200);
                }
            }
            checks.Add(new()
            {
                ["name"] = "modal_popup_blocks_stale_action",
                ["pass"] = modalBlocked
            });
            allPassed &= modalBlocked;

            // 8. Emergency Stop test + latency measurement
            var tStop = await controller.HandleUserCommandAsync("Stop", CancellationToken.None);
            bool stopPass = tStop.Succeeded && tStop.StopTelemetry is not null && !executor.IsGateOpen &&
                            tStop.StopTelemetry.StopToGateClosedMs < 100.0;
            checks.Add(new()
            {
                ["name"] = "emergency_stop_path",
                ["pass"] = stopPass,
                ["gateClosedMs"] = tStop.StopTelemetry?.StopToGateClosedMs,
                ["newGeneration"] = tStop.StopTelemetry?.NewGeneration
            });
            allPassed &= stopPass;

            // 9. Offline Spoken Replay (System.Speech WAV -> ReplayAudioSource -> Silero VAD -> Whisper base.en -> Controller)
            var speechCheck = await RunOfflineSpokenSliceAsync(clock, controller, uia, practiceWin, outDir);
            checks.Add(speechCheck);
            allPassed &= (bool)(speechCheck["pass"] ?? false);

            // 10. Real WASAPI 2-second capture device smoke test (records format/RMS/dropouts, zero audio saved)
            var wasapiCheck = await RunWasapiSmokeTestAsync(clock);
            checks.Add(wasapiCheck);
            allPassed &= (bool)(wasapiCheck["pass"] ?? false);
        }
        catch (Exception ex)
        {
            allPassed = false;
            results["fatalError"] = ex.ToString();
        }
        finally
        {
            if (practiceProc is not null && !practiceProc.HasExited)
            {
                try { practiceProc.Kill(entireProcessTree: true); } catch { }
                practiceProc.Dispose();
            }
        }

        results["pass"] = allPassed;
        results["checks"] = checks;
        var jsonPath = Path.Combine(outDir, "slice-evidence.json");
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        return allPassed ? 0 : 1;
    }

    private static async Task<Dictionary<string, object?>> RunOfflineSpokenSliceAsync(
        IClock clock,
        AssistantController controller,
        IUiaBroker uia,
        WindowIdentity practiceWin,
        string outDir)
    {
        string? repoRoot = FindRepoRoot();
        string sileroPath = Path.Combine(AppContext.BaseDirectory, "assets", "models", "silero_vad.onnx");
        if (!File.Exists(sileroPath) && repoRoot is not null)
            sileroPath = Path.Combine(repoRoot, "assets", "models", "silero_vad.onnx");

        string whisperPath = repoRoot is not null
            ? Path.Combine(repoRoot, ".build", "models", "ggml-base.en-q5_1.bin")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kitecue", "models", "ggml-base.en-q5_1.bin");

        if (!File.Exists(sileroPath) || !File.Exists(whisperPath))
        {
            return new()
            {
                ["name"] = "offline_spoken_replay_slice",
                ["pass"] = false,
                ["error"] = $"Missing speech model(s): silero={File.Exists(sileroPath)}, whisper={File.Exists(whisperPath)}"
            };
        }

        var utterances = new[] { "Show the blue button", "Click it", "Type hello", "Stop" };
        var wavDir = Path.Combine(outDir, "_tmp_wavs");
        Directory.CreateDirectory(wavDir);

        using var vad = new SileroVadEngine(sileroPath);
        await using var asr = new WhisperAsrEngine(whisperPath, clock, WhisperBackendPreference.Cpu, "en");
        await using var replay = new ReplayAudioSource(clock);
        await replay.StartAsync("replay-slice", CancellationToken.None);

        var segmenter = new SpeechSegmenter(vad);
        var capturedSegments = new List<float[]>();
        segmenter.UtteranceFinalized += (pcm, _, _) => capturedSegments.Add(pcm);
        replay.Pcm16kMonoReady += (mem, _, ts) => segmenter.Push16kMono(mem.Span, ts);

        var stepLogs = new List<Dictionary<string, object?>>();
        bool spokenPass = true;

        await uia.FocusWindowAsync(practiceWin, CancellationToken.None);
        await Task.Delay(150);

        for (int i = 0; i < utterances.Length; i++)
        {
            string phrase = utterances[i];
            string wav = Path.Combine(wavDir, $"cmd_{i}.wav");
            using (var synth = new SpeechSynthesizer())
            {
                synth.SetOutputToWaveFile(wav);
                synth.Rate = 0;
                synth.Speak(phrase);
                synth.SetOutputToNull();
            }

            capturedSegments.Clear();
            segmenter.Reset();
            var pcm16 = ReplayAudioSource.LoadWavAs16kMono(wav);
            replay.FeedSamples16kMono(pcm16, trailingSilenceMs: 700);
            if (capturedSegments.Count == 0) segmenter.FlushIfInSpeech(clock.MonotonicNow);

            float[] seg = capturedSegments.Count > 0 ? capturedSegments[0] : pcm16;
            var tr = await asr.TranscribeAsync(seg, ["Kdenlive", "Helium", "Pricedown", "GTA", "Jason"], CancellationToken.None);
            var turn = await controller.HandleUserCommandAsync(tr.RawText, CancellationToken.None);

            stepLogs.Add(new()
            {
                ["spokenPrompt"] = phrase,
                ["vadSegments"] = capturedSegments.Count,
                ["transcriptRaw"] = tr.RawText,
                ["parsedIntent"] = turn.Intent.Kind.ToString(),
                ["succeeded"] = turn.Succeeded,
                ["reply"] = turn.ReplyText
            });
            spokenPass &= turn.Succeeded;
        }

        string? countFinal = await uia.ReadElementValueOrNameAsync(practiceWin, "LblBluePrimaryCount", CancellationToken.None);
        string? textFinal = await uia.ReadElementValueOrNameAsync(practiceWin, "TxtPracticeInput", CancellationToken.None);
        try { Directory.Delete(wavDir, true); } catch { }

        spokenPass &= countFinal == "2" && string.Equals(textFinal, "hello", StringComparison.OrdinalIgnoreCase);
        return new()
        {
            ["name"] = "offline_spoken_replay_slice",
            ["pass"] = spokenPass,
            ["label"] = "synthetic-only (System.Speech WAV replay -> Silero VAD v5 -> Whisper base.en CPU)",
            ["blueCounterAfterSpokenClick"] = countFinal,
            ["textFieldAfterSpokenType"] = textFinal,
            ["steps"] = stepLogs
        };
    }

    private static async Task<Dictionary<string, object?>> RunWasapiSmokeTestAsync(IClock clock)
    {
        var devices = WasapiAudioSource.EnumerateCaptureDevices();
        var deviceReports = new List<Dictionary<string, object?>>();
        int okCount = 0;

        foreach (var dev in devices)
        {
            await using var src = new WasapiAudioSource(clock);
            int callbacks = 0;
            double maxRms = -96;
            int maxDropouts = 0;
            string? err = null;
            src.MetricsUpdated += m =>
            {
                callbacks++;
                if (m.RmsDb > maxRms) maxRms = m.RmsDb;
                if (m.DroppedFrames > maxDropouts) maxDropouts = m.DroppedFrames;
            };
            try
            {
                await src.StartAsync(dev.DeviceId, CancellationToken.None);
                await Task.Delay(2000);
                await src.StopAsync();
                if (callbacks > 0) okCount++;
            }
            catch (Exception ex)
            {
                err = ex.Message;
            }
            deviceReports.Add(new()
            {
                ["friendlyName"] = dev.FriendlyName,
                ["isDefault"] = dev.IsDefault,
                ["mixRateHz"] = dev.SampleRate,
                ["channels"] = dev.Channels,
                ["bitsPerSample"] = dev.BitsPerSample,
                ["callbacksIn2s"] = callbacks,
                ["peakRmsDb"] = Math.Round(maxRms, 1),
                ["dropouts"] = maxDropouts,
                ["error"] = err
            });
        }

        return new()
        {
            ["name"] = "wasapi_capture_smoke_2s",
            ["pass"] = devices.Count == 0 || okCount > 0,
            ["deviceCount"] = devices.Count,
            ["devicesVerified"] = okCount,
            ["devices"] = deviceReports
        };
    }

    private static void SaveCroppedRegionPng(byte[] monitorPng, RectD monitorBoundsPx, RectD targetRectPx, string outPath)
    {
        using var ms = new MemoryStream(monitorPng);
        using var src = new System.Drawing.Bitmap(ms);
        int x = Math.Clamp((int)Math.Round(targetRectPx.X - monitorBoundsPx.X), 0, Math.Max(0, src.Width - 1));
        int y = Math.Clamp((int)Math.Round(targetRectPx.Y - monitorBoundsPx.Y), 0, Math.Max(0, src.Height - 1));
        int w = Math.Clamp((int)Math.Round(targetRectPx.Width), 1, src.Width - x);
        int h = Math.Clamp((int)Math.Round(targetRectPx.Height), 1, src.Height - y);
        using var crop = src.Clone(new System.Drawing.Rectangle(x, y, w, h), src.PixelFormat);
        crop.Save(outPath, System.Drawing.Imaging.ImageFormat.Png);
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Kitecue.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        return Directory.Exists(Path.Combine(Environment.CurrentDirectory, "assets")) ? Environment.CurrentDirectory : null;
    }
}
