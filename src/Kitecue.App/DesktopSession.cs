using System.Text;
using Kitecue.Audio;
using Kitecue.Core;
using Kitecue.Providers;
using Kitecue.Windows;

namespace Kitecue.App;

public partial class App
{
    private CancellationTokenSource? _turn;
    private SettingsWindow? _settingsWindow;
    private readonly SessionUsageTracker _usage = new();
    private readonly CapabilityStore _capStore = new();
    private readonly DpapiCredentialStore _credentials = new();

    private DesktopObservationService? _agentObserver;
    private AgentConversationMemory? _agentMemory;
    private InterruptionController? _interruption;
    private DesktopAgentOrchestrator? _agent;
    private AppDiscoveryLauncher? _appLauncher;
    private volatile bool _isAgentActing;
    private volatile bool _ttsSpeaking;
    private DateTimeOffset _lastTtsEndedUtc = DateTimeOffset.MinValue;

    // Optional test override used only by production-path --selftest agent-e2e
    internal IModelProvider? TestProviderOverride { get; set; }
    internal ModelCapabilityProfile? TestCapabilityOverride { get; set; }

    private void InitializeDesktopAgent(
        IUiaBroker uia,
        ICapture capture,
        IInput input,
        AppDiscoveryLauncher launcher,
        IOverlayPresenter overlay,
        AuthorityPolicy policy,
        SessionReducer reducer,
        IClock clock)
    {
        _appLauncher = launcher;
        _agentObserver = new DesktopObservationService(uia, capture, overlay, reducer);
        _agentMemory = new AgentConversationMemory();
        _interruption = new InterruptionController();
        _agent = new DesktopAgentOrchestrator(
            uia, input, launcher, overlay, _agentObserver, policy, reducer,
            _agentMemory, _interruption, MonitorHelpers.GetMonitors, clock);

        _agent.DisplayChart=(spec,token)=>Dispatcher.InvokeAsync(()=>{
            token.ThrowIfCancellationRequested();
            PresentChart(spec);
        },System.Windows.Threading.DispatcherPriority.Normal,token).Task;
        _agent.PlaceNote=(json,token)=>Dispatcher.InvokeAsync(()=>{
            token.ThrowIfCancellationRequested();
            if(_controlStrip==null)throw new InvalidOperationException("The reply bar is unavailable.");
            using var data=System.Text.Json.JsonDocument.Parse(json);
            var note=data.RootElement;
            _pinnedNote??=new FloatingReply(_controlStrip);
            if(note.TryGetProperty("clear",out var clear)&&clear.ValueKind==System.Text.Json.JsonValueKind.True)_pinnedNote.Dismiss();
            else _pinnedNote.Pin(note.GetProperty("text").GetString()!,
                note.TryGetProperty("x",out var x)?x.GetDouble():.88,
                note.TryGetProperty("y",out var y)?y.GetDouble():.25,
                note.TryGetProperty("size",out var size)?size.GetInt32():24);
        },System.Windows.Threading.DispatcherPriority.Normal,token).Task;
        _agent.WaitForSpeechAsync = ct => _voice?.WaitForSpeechAsync(ct) ?? Task.CompletedTask;
        _agent.CustomAppLauncher = (app, folder, newDoc, ct) =>
            launcher.LaunchSafeWithTargetAsync(app, folder, newDoc, uia, ct);
        _agent.OpenBrowserUrl = (url, ct) =>
            launcher.OpenUrlInDefaultBrowserAsync(url, uia, ct);
        _agent.GetDefaultBrowserProcessName = AppDiscoveryLauncher.GetDefaultBrowserProcessName;
        _agent.TrimVideo = async (inputPath, start, end, timeoutMs, ct) =>
        {
            var inst = Kitecue.Kdenlive.KdenliveLocator.Discover(SettingsStore.Load().KdenliveInstallOverride, probeVersion: false);
            if (inst is null)
                return new TrimVideoResult(false, false, false, "Kdenlive / FFmpeg installation was not found.");
            var res = await Kitecue.Media.VideoTrimmer.TrimAsync(inst.FfmpegExe, inst.FfprobeExe, inputPath, start, end, timeoutMs, ct).ConfigureAwait(false);
            return new TrimVideoResult(res.Succeeded, res.Verified, res.NeedsClarification, res.Message, res.OutputPath, res.ExpectedDurationSec, res.ActualDurationSec);
        };

        _agentObserver.ScreenSharingChanged += (sharing, detail) =>
            Dispatcher.BeginInvoke(() => { if (!sharing || _turn?.IsCancellationRequested == false) _controlStrip?.SetScreenSharing(sharing, detail); });

        _agent.StatusChanged += (state, detail, targetTitle) =>
        {
            long epoch = Interlocked.Read(ref _uiEpoch);
            Dispatcher.BeginInvoke(() =>
            {
                if (epoch != _uiEpoch || _turn == null || _turn.IsCancellationRequested || _controlStrip is null) return;
                _isAgentActing = state is DesktopAgentState.Working or DesktopAgentState.Verifying or DesktopAgentState.Thinking;
                _controlStrip.SetAgentState(state, _agent.HasPausedTask);
                if (!string.IsNullOrWhiteSpace(targetTitle))
                    _controlStrip.SetTargetWindow(targetTitle);
                if (state is DesktopAgentState.Thinking or DesktopAgentState.LookingAtScreen or DesktopAgentState.Working or DesktopAgentState.Verifying)
                {
                    _controlStrip.Headline.Text = state switch
                    {
                        DesktopAgentState.Thinking => "Thinking…",
                        DesktopAgentState.LookingAtScreen => "Looking at screen…",
                        DesktopAgentState.Verifying => "Verifying…",
                        _ => "Working…"
                    };
                    _controlStrip.Progress(state == DesktopAgentState.Verifying ? "Checking the result…" : detail);
                }
            });
        };

        _agent.ConfirmationHandler = (req, ct) =>
            Dispatcher.InvokeAsync(() => _controlStrip is not null
                ? _controlStrip.PromptConfirmationAsync(req, ct)
                : Task.FromResult(false)).Task.Unwrap();

        ApplySettingsToPolicy(SettingsStore.Load(), policy);
    }

    private void ApplySettingsToPolicy(KitecueSettings settings, AuthorityPolicy policy)
    {
        policy.SetPermissionMode(settings.PermissionMode, settings.GetAllowedAppsList());
        _usage.MaxRequestsCap = Math.Max(5, settings.MaxSessionRequests);
        _usage.MaxCostUsdCap = Math.Max(0.10m, settings.MaxSessionCostUsd);
        if (_agent is not null) _agent.PointerSpeed = settings.PointerSpeed;
    }

    private void PauseTurn(string reason)
    {
        _isAgentActing = false;
        _tts?.StopImmediately();
        _holdQueue = _turn != null || _agent?.HasPausedTask == true;
        _agent?.Interruption.Pause(reason);
        _awaitingClarification = false;
        _input?.ReleaseAllOwnedInput();
        _controlStrip?.ResolveConfirmation(false);
        _pinnedNote?.Dismiss();
        _overlayManager?.ClearAnnotations();
        _controlStrip?.SetAgentState(DesktopAgentState.Paused, hasPausedTask: true);
        _controlStrip?.Display("Paused", $"{reason} Click Resume or say “Continue” when ready.", hasPausedTask: true);
    }

    private void StopTurn(string reason)
    {
        _isAgentActing = false;
        _uiEpoch++;
        EndVoice();
        _pendingCommands.Clear();
        _holdQueue = false;
        SettingsStore.EndGrant();
        _controller?.Policy.RevokeSessionPermissions();
        _turn?.Cancel();
        _settingsWindow?.StopListening();
        _tts?.StopImmediately();
        _agent?.Interruption.Stop(reason, _input, _tts);
        _agent?.ClearPausedTask();
        _controller?.TriggerEmergencyStop(reason, disarmMic: true);
        _pinnedNote?.Dismiss();
        _overlayManager?.ClearAnnotations();
        _controlStrip?.ResolveConfirmation(false);
        _controlStrip?.SetScreenSharing(false, "");
        _controlStrip?.SetAgentState(DesktopAgentState.Ready, hasPausedTask: false);
        _controlStrip?.Display("Stopped", "Session ended. Microphone off.");
    }

    private void OpenSettings()
    {
        if (_turn != null || _session != null || _muted) StopTurn("Settings opened");
        _tts?.StopImmediately();
        if (_settingsWindow == null)
        {
            _settingsWindow = new SettingsWindow(SettingsStore.Load(), _credentials, _capStore, _usage);
            _settingsWindow.Closed += (_, _) =>
            {
                _settingsWindow = null;
                if (_controller is not null)
                    ApplySettingsToPolicy(SettingsStore.Load(), _controller.Policy);
                _controlStrip?.Show();
                _controlStrip?.Ready();
            };
        }
        _controlStrip?.Hide();
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private async Task RunTurnAsync(string? typed = null, IAudioSource? replay = null, bool handsFree = false, CancellationToken release = default)
    {
        if (_controlStrip is not { } view || _controller is not { } controller || _uia is null) return;

        // If user sends a spoken/typed stop or pause while a turn is already active, handle it cleanly
        if (_turn != null)
        {
            if (typed != null && IsPausePhrase(typed)) { PauseTurn("Paused by user."); return; }
            if (typed != null && LocalIntentParser.IsFastStopPhrase(typed)) { StopTurn("Stopped by user."); return; }
            StopTurn("Interrupted");
            if (typed == null) return;
        }

        if (_settingsWindow != null) { _settingsWindow.Activate(); return; }

        using var turn = new CancellationTokenSource();
        _uiEpoch++;
        _turn = turn;
        var ct = turn.Token;
        var settings = TestProviderOverride != null ? new KitecueSettings { PermissionMode = SessionPermissionMode.SelectedApps, AllowedAppsCsv = "Kitecue" } : replay == null ? SettingsStore.Load() : new KitecueSettings { SpeakReplies = false };
        ApplySettingsToPolicy(settings, controller.Policy);

        bool listening = typed == null;
        string? caption = null;
        try
        {
            view.Show();
            _tts?.StopImmediately();
            _ttsSpeaking = false;

            // Echo-safe cooldown before opening microphone after TTS playback
            if (typed == null && replay == null && (_ttsSpeaking || (DateTimeOffset.UtcNow - _lastTtsEndedUtc) < TimeSpan.FromMilliseconds(350)))
            {
                _tts?.StopImmediately();
                _ttsSpeaking = false;
                await Task.Delay(350, ct);
            }

            var text = typed;
            if (text == null)
            {
                view.SetAgentState(DesktopAgentState.Listening);
                view.Display("Starting microphone…", "Wait for the level bar before speaking.", busy: true);
                var start = new Progress<string>(name =>
                {
                    if (_turn == turn && listening && !ct.IsCancellationRequested)
                    {
                        view.SetAgentState(DesktopAgentState.Listening);
                        view.Display("Listening…", name, busy: true, listening: true);
                    }
                });
                var level = new Progress<double>(v =>
                {
                    if (_turn == turn && listening && !ct.IsCancellationRequested) view.Level(v);
                });
                var result = await Task.Run(async () =>
                {
                    await using var input = replay ?? new WasapiAudioSource(new SystemClock());
                    return await VoiceTurn.ListenAsync(input, settings, start, level, () =>
                        Dispatcher.InvokeAsync(() =>
                        {
                            if (_turn != turn || ct.IsCancellationRequested) return;
                            listening = false;
                            view.SetAgentState(DesktopAgentState.Transcribing);
                            view.Display("Transcribing…", "Processing your voice on this PC.", busy: true);
                        }), ct, release);
                }, ct);
                ct.ThrowIfCancellationRequested();
                listening = false;
                controller.UpdateAudioDiagnostics(result.Device, result.Peak);
                text = result.Text;
            }

            if (view.Replies.TryCommand(text)) { view.SetAgentState(DesktopAgentState.Ready); view.Headline.Text = "Ready"; return; }
            caption = (typed == null || handsFree ? "Heard: " : "You: ") + text;
            view.SetAgentState(DesktopAgentState.Thinking);
            view.Display("Thinking…", "Understanding your request…", caption, busy: true);

            if (replay != null && LocalIntentParser.Parse(text).Kind != IntentKind.LocalDiagnostic)
                throw new InvalidOperationException("Unexpected synthetic transcript.");

            var (reply, finalState) = await RespondAsync(text, typed == null || handsFree, settings, ct);
            ct.ThrowIfCancellationRequested();

            if (_agentMemory is not null)
                view.UpdateHistory(_agentMemory.GetTurns());

            _awaitingClarification = finalState == DesktopAgentState.WaitingForUser && reply.TrimEnd().EndsWith('?');
            _holdQueue = (finalState is DesktopAgentState.Paused or DesktopAgentState.WaitingForUser) &&
                (!_pendingCommands.TryPeek(out var queued) || queued.Text != "Continue");
            if (finalState == DesktopAgentState.Error) _pendingCommands.Clear();
            view.SetAgentState(finalState, _agent?.HasPausedTask == true);
            string headline = finalState switch
            {
                DesktopAgentState.Paused => "Paused",
                DesktopAgentState.WaitingForUser => "Waiting for you",
                DesktopAgentState.Error => "Needs attention",
                DesktopAgentState.Done => "Done",
                _ => "Ready"
            };
            view.Display(headline, reply, caption, busy: false, listening: false, hasPausedTask: _agent?.HasPausedTask == true);

            if (typed == null && settings.SpeakReplies && _tts != null && reply.Length <= 260 && finalState != DesktopAgentState.Error)
            {
                _ttsSpeaking = true;
                _ = _tts.SpeakAsync(reply, CancellationToken.None).ContinueWith(t =>
                {
                    _ = t.Exception;
                    _ttsSpeaking = false;
                    _lastTtsEndedUtc = DateTimeOffset.UtcNow;
                }, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e)
        {
            if (!ct.IsCancellationRequested)
            {
                _pendingCommands.Clear();
                view.SetAgentState(DesktopAgentState.Error);
                view.Display("Error", e is UnauthorizedAccessException
                    ? "Enable microphone access for desktop apps in Windows Privacy settings."
                    : listening
                        ? "Check your microphone in Settings. " + e.Message
                        : e is OperationCanceledException ? "The request timed out." : e.Message, caption);
            }
        }
        finally
        {
            _isAgentActing = false;
            if (_turn == turn) _turn = null;
            if (release.CanBeCanceled) { _pushRelease?.Dispose(); _pushRelease = null; }
            if (!_pumping && _pendingCommands.Count > 0) _ = PumpAsync();
        }
    }

    private async Task<(string Reply, DesktopAgentState State)> RespondAsync(
        string text, bool spoken, KitecueSettings settings, CancellationToken ct)
    {
        var intent = LocalIntentParser.Parse(text);
        var q = intent.NormalizedText.Replace('’', '\'');

        // 1. Deterministic instant local commands (never require network or model latency)
        if (intent.Kind == IntentKind.LocalDiagnostic)
            return (spoken ? "Yes, I can hear you." : "I received your text. Click Start talking to test your voice.", DesktopAgentState.Done);

        if (intent.Kind == IntentKind.Mute)
        {
            StopTurn("Microphone muted");
            return ("Microphone muted.", DesktopAgentState.Ready);
        }

        if (IsPausePhrase(text))
        {
            _agent?.Interruption.Pause("Paused so you can review.");
            return ("Paused. Review it and say “Continue” when you want me to resume.", DesktopAgentState.Paused);
        }

        if (intent.Kind == IntentKind.Stop)
        {
            _agent?.Interruption.Stop("Stopped", _input, _tts);
            _agent?.ClearPausedTask();
            return ("Stopped.", DesktopAgentState.Ready);
        }

        if (intent.Kind == IntentKind.ClearAnnotations)
        {
            _pinnedNote?.Dismiss();
            _overlayManager?.ClearAnnotations();
            return ("Cleared overlay highlights.", DesktopAgentState.Done);
        }

        if (q is "what time is it" or "time" or "what is the time")
            return (DateTime.Now.ToString("h:mm tt"), DesktopAgentState.Done);

        if (q is "what day is it" or "what is the date" or "date")
            return (DateTime.Now.ToString("dddd, MMMM d, yyyy"), DesktopAgentState.Done);

        if (q is "what's open" or "what s open" or "whats open" or "what is open" or "list windows" or "list apps" or "what apps are open" or "what windows are open")
        {
            var windows = await _uia!.ListTopLevelWindowsAsync(ct);
            var names = windows.Where(w => w.ProcessId != Environment.ProcessId && w.Title != "Program Manager")
                .Select(w => w.ProcessName).Distinct(StringComparer.OrdinalIgnoreCase).Take(12);
            var list = string.Join(", ", names);
            return (list.Length == 0 ? "I couldn't find any other windows." : "Open windows: " + list, DesktopAgentState.Done);
        }

        // Continue / Resume paused agent task
        if (IsContinuePhrase(q) && _agent is not null && _agent.HasPausedTask)
        {
            return await RunAiDesktopAgentAsync(text, settings, resumePaused: true, ct);
        }

        // Unambiguous single-app launch ONLY (never intercept compound requests like "Open Notepad and write...")
        if (TestProviderOverride == null && settings.PermissionMode != SessionPermissionMode.ViewOnly && intent.Kind == IntentKind.FocusOrLaunch && IsSimpleSingleAppLaunch(q, intent.AppName))
        {
            if (_voice is { } speech) await speech.WaitForSpeechAsync(ct);
            ct.ThrowIfCancellationRequested();
            var launched = await _appLauncher!.FocusOrLaunchAsync(intent.AppName!, _uia!, ct);
            if (launched is not null)
            {
                ct.ThrowIfCancellationRequested();
                var actual = await _uia!.GetForegroundWindowAsync(ct);
                if (actual is null || !actual.MatchesSameWindow(launched))
                    return ("The app was launched, but I couldn’t confirm focus.", DesktopAgentState.Error);
                _agentMemory?.RecordActiveWindow(launched);
                _agentMemory?.AddTurn("user",text);
                _agentMemory?.AddTurn("assistant","Opened " + launched.ProcessName);
                _controlStrip?.SetTargetWindow(launched.Title);
                return ($"Opened {launched.Title}.", DesktopAgentState.Done);
            }
            if (settings.LocalOnlyMode && TestProviderOverride is null)
                return ($"I couldn't find or open '{intent.AppName}'.", DesktopAgentState.Error);
        }

        if(_agent!=null && _controlStrip?.ManualModeOverride is null or AssistantMode.Do &&
           DesktopAgentOrchestrator.ParseScroll(text) is { } scroll)
        {
            var result=await _agent.ScrollForegroundAsync(scroll.direction,scroll.amount,ct);
            return (result.Message,result.Verified?DesktopAgentState.Done:DesktopAgentState.Ready);
        }

        // 2. Everything else goes to the AI Desktop Agent when an AI model is configured (no "Ask" prefix required!)
        if (!settings.LocalOnlyMode || TestProviderOverride is not null)
        {
            return await RunAiDesktopAgentAsync(text, settings, resumePaused: false, ct);
        }

        // 3. Fallback when user intentionally chose "Local commands only"
        if (intent.Kind is IntentKind.Point or IntentKind.Invoke or IntentKind.Dictation)
        {
            var target = (await _uia!.ListTopLevelWindowsAsync(ct)).FirstOrDefault(w =>
                w.ProcessId != Environment.ProcessId && !w.IsMinimized && w.Title != "Program Manager");
            if (target == null) return ("Bring a window to the front and try again.", DesktopAgentState.Error);
            if (_controller!.Reducer.GetSnapshot().BoundWindow is not { } bound || !target.MatchesSameWindow(bound))
                _controller.Reducer.BindWindow(target);
            if (!target.IsForeground && !await _uia.FocusWindowAsync(target, ct))
                return ("Activate that window and try again.", DesktopAgentState.Error);
            var res = await _controller.HandleUserCommandAsync(text, ct);
            return (res.ReplyText, res.Succeeded ? DesktopAgentState.Done : DesktopAgentState.Error);
        }

        return ("Local-only mode is active. Connect an AI provider in Settings → Models for natural-language desktop control, or try “Open Notepad”, “Open Calculator”, or “List windows”.", DesktopAgentState.Ready);
    }

    private async Task<(string Reply, DesktopAgentState State)> RunAiDesktopAgentAsync(
        string userRequest, KitecueSettings settings, bool resumePaused, CancellationToken ct)
    {
        if (_agent is null)
            return ("Desktop agent is not initialized.", DesktopAgentState.Error);

        using var adapter = new ProviderAgentAdapter(_credentials, _capStore, new SystemClock(), _usage);
        IModelProvider? provider;
        ModelCapabilityProfile profile;
        string modelId;

        string? requestedEffort = null;
        if (TestProviderOverride is not null)
        {
            provider = TestProviderOverride;
            modelId = TestCapabilityOverride?.ModelId ?? "test-model";
            profile = TestCapabilityOverride ?? new ModelCapabilityProfile(
                provider.ProviderId, modelId,
                CapabilityStatus.VerifiedForRole, CapabilityStatus.VerifiedForRole,
                CapabilityStatus.VerifiedForRole, CapabilityStatus.VerifiedForRole,
                CapabilityStatus.VerifiedForRole, CapabilityStatus.VerifiedForRole,
                CapabilityStatus.VerifiedForRole, "Test provider");
        }
        else
        {
            var sel = new ActiveProviderSelection(
                settings.ActivePlannerProvider,
                settings.GetActiveModelId(),
                settings.MantleRegion,
                settings.OpenRouterDataCollection,
                settings.AllowOpenRouterCloudAudio,
                settings.MantleRouteOverride);

            var (resolved, accountHash, region, endpoint, err) = adapter.Resolve(sel);
            if (resolved is null)
                return (err ?? "Select and connect an AI model in Settings → Models.", DesktopAgentState.Error);

            provider = resolved;
            modelId = sel.ModelId;
            profile = adapter.Resolver.GetCachedProfile(sel.ProviderId, accountHash, region, modelId, endpoint);

            if (provider is ChatGptPlan plan)
            {
                requestedEffort = plan.ResolveEffectiveEffort(modelId, settings.ModelReasoningEffort);
                _agent.OnEffortRejected = (m, eff) =>
                {
                    if (string.Equals(eff, "none", StringComparison.OrdinalIgnoreCase))
                        plan.RememberEffortNoneSupport(m, false);
                };
            }
            else
            {
                _agent.OnEffortRejected = null;
            }
        }

        var budget = new DesktopAgentBudget(
            MaxActionsPerTask: Math.Clamp(settings.MaxActionsPerTask, 1, 100),
            MaxProviderRequests: Math.Clamp(settings.MaxProviderRequestsPerTask, 2, 100),
            MaxTaskDurationSeconds: Math.Clamp(settings.MaxTaskDurationSeconds, 15, 600));

        DesktopAgentResult result = resumePaused
            ? await _agent.ResumePausedTaskAsync(provider, modelId, profile, budget, userRequest.StartsWith("Continue from ", StringComparison.OrdinalIgnoreCase) ? userRequest[14..] : null, ct, requestedEffort)
            : await _agent.RunTaskAsync(provider, modelId, profile, userRequest, _controlStrip?.ManualModeOverride, budget, ct, requestedEffort);

        if (TestProviderOverride is null)
        {
            string effortLabel = result.Metrics.EffectiveEffort
                ?? requestedEffort
                ?? (provider is ChatGptPlan ? (string.IsNullOrWhiteSpace(settings.ModelReasoningEffort) ? "Auto" : settings.ModelReasoningEffort) : "default");
            TaskMetricsLogger.Append(
                System.IO.Path.Combine(SettingsStore.DataDirectory, "task-metrics.jsonl"),
                new TaskMetricsEntry(
                    TimestampUtc: DateTimeOffset.UtcNow,
                    Provider: provider.ProviderId,
                    Model: modelId,
                    Effort: effortLabel,
                    Requests: result.Metrics.ProviderRequests,
                    InputTokens: result.Metrics.PromptTokens,
                    CachedTokens: result.Metrics.CachedTokens,
                    OutputTokens: result.Metrics.CompletionTokens,
                    ModelMs: Math.Round(result.Metrics.ModelMs, 1),
                    TotalMs: Math.Round(result.Metrics.TotalMs, 1),
                    Actions: result.Metrics.ToolCallsExecuted,
                    Outcome: result.FinalState.ToString()));
        }

        return (result.Reply, result.FinalState);
    }

    private static bool IsPausePhrase(string text)
    {
        var norm = LocalIntentParser.Normalize(text);
        return norm is "pause" or "wait" or "hold on" or "stop working" or "let me review" or "let me review it"
            || norm.Contains("let me review", StringComparison.Ordinal)
            || norm.StartsWith("stop working", StringComparison.Ordinal);
    }

    private static bool IsContinuePhrase(string norm) =>
        norm is "continue" or "resume" or "keep going" or "go on"
        || norm.StartsWith("continue from", StringComparison.Ordinal)
        || norm.StartsWith("resume ", StringComparison.Ordinal);

    private static bool IsSimpleSingleAppLaunch(string norm, string? appName)
    {
        if (string.IsNullOrWhiteSpace(appName)) return false;
        // Compound clauses must ALWAYS go to the AI agent
        string[] compoundMarkers = [" and ", " then ", " to ", " write ", " type ", " calculate ", " show ", " sort ", " navigate ", " find ", " search ", " open a ", " new tab"];
        if (compoundMarkers.Any(m => norm.Contains(m, StringComparison.Ordinal))) return false;
        return appName.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 2;
    }
}
