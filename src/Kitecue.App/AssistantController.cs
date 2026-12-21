using Kitecue.Core;

namespace Kitecue.App;

public sealed record CommandTurnResult(
    bool Succeeded,
    ParsedIntent Intent,
    string ReplyText,
    EffectResult? Effect = null,
    UiObservation? Observation = null,
    StopTelemetry? StopTelemetry = null);

/// <summary>
/// Central controller authorizing all desktop effects, deterministic local commands,
/// anaphoric target resolution, ambiguity clarification, and high-priority interruption.
/// </summary>
public sealed class AssistantController : IAsyncDisposable
{
    private readonly SessionReducer _reducer;
    private readonly AuthorityPolicy _policy;
    private readonly EffectExecutor _executor;
    private readonly IUiaBroker _uia;
    private readonly ICapture _capture;
    private readonly IAppLauncher _launcher;
    private readonly IOverlayPresenter _overlay;
    private readonly ITts? _tts;
    private readonly IClock _clock;

    private AudioMetrics? _latestAudioMetrics;
    private AudioDeviceInfo? _latestAudioDevice;

    public AssistantController(
        SessionReducer reducer,
        AuthorityPolicy policy,
        EffectExecutor executor,
        IUiaBroker uia,
        ICapture capture,
        IAppLauncher launcher,
        IOverlayPresenter overlay,
        IClock clock,
        ITts? tts = null)
    {
        _reducer = reducer;
        _policy = policy;
        _executor = executor;
        _uia = uia;
        _capture = capture;
        _launcher = launcher;
        _overlay = overlay;
        _clock = clock;
        _tts = tts;
    }

    public SessionReducer Reducer => _reducer;
    public AuthorityPolicy Policy => _policy;
    public EffectExecutor Executor => _executor;

    public void UpdateAudioDiagnostics(AudioDeviceInfo? device, AudioMetrics? metrics)
    {
        _latestAudioDevice = device;
        _latestAudioMetrics = metrics;
    }

    public StopTelemetry TriggerEmergencyStop(string reason, bool disarmMic = false)
    {
        _overlay.ClearAnnotations();
        return _executor.TriggerStop(reason, AssistantState.Cancelled, disarmMic);
    }

    public async Task<CommandTurnResult> HandleUserCommandAsync(string rawText, CancellationToken ct)
    {
        var intent = LocalIntentParser.Parse(rawText);
        var snap = _reducer.GetSnapshot();

        switch (intent.Kind)
        {
            case IntentKind.Stop:
            {
                var telemetry = TriggerEmergencyStop($"User stop: '{intent.RawText}'");
                return new CommandTurnResult(true, intent, "Stopped.", StopTelemetry: telemetry);
            }

            case IntentKind.PauseReview:
            {
                var telemetry = _executor.TriggerStop("User requested review", AssistantState.Reviewing);
                return new CommandTurnResult(true, intent, "Paused all actions. Reviewing.", StopTelemetry: telemetry);
            }

            case IntentKind.Review:
            {
                _executor.HoldDispatchGate();
                _reducer.Transition(AssistantState.Reviewing, "Left open for review (no mutations).");
                return new CommandTurnResult(true, intent, "Leaving it open for your review. No export or edits will run.");
            }

            case IntentKind.Mute:
            {
                _reducer.SetMic(MicSubstate.Muted, "Muted by user command");
                _executor.TriggerStop("Muted microphone", AssistantState.Paused, disarmMic: false);
                return new CommandTurnResult(true, intent, "Microphone muted.");
            }

            case IntentKind.BlockExport:
            {
                _reducer.AddConstraint(SessionConstraints.BlockExport);
                return new CommandTurnResult(true, intent, "Understood. Export/render is blocked until you release this constraint and confirm a new destination.");
            }

            case IntentKind.ClearAnnotations:
            {
                _overlay.ClearAnnotations();
                return new CommandTurnResult(true, intent, "Cleared annotations.");
            }

            case IntentKind.LocalDiagnostic:
            {
                string dev = _latestAudioDevice?.FriendlyName ?? "No microphone active";
                string lvl = _latestAudioMetrics is null
                    ? "level unavailable"
                    : $"{_latestAudioMetrics.RmsDb:0.0} dBFS" +
                      (_latestAudioMetrics.IsClipping ? " (CLIPPING)" :
                       _latestAudioMetrics.IsSilent ? " (SILENT)" :
                       _latestAudioMetrics.IsLowVolume ? " (LOW VOLUME)" : " (OK)");
                string msg = $"Heard \"{intent.RawText}\" locally on {dev} ({lvl}). No cloud call made.";
                _reducer.Transition(AssistantState.Finished, msg, AssistantMode.Ask);
                return new CommandTurnResult(true, intent, msg);
            }

            case IntentKind.Point:
            {
                return await HandlePointAsync(intent, ct).ConfigureAwait(false);
            }

            case IntentKind.Invoke:
            {
                return await HandleInvokeAsync(intent, ct).ConfigureAwait(false);
            }

            case IntentKind.Dictation:
            {
                return await HandleDictationAsync(intent, ct).ConfigureAwait(false);
            }

            case IntentKind.FocusOrLaunch:
            {
                if (string.IsNullOrWhiteSpace(intent.AppName))
                    return new CommandTurnResult(false, intent, "Which application should I open?");
                _reducer.Transition(AssistantState.Acting, $"Opening {intent.AppName}...", AssistantMode.Do);
                var win = await _launcher.FocusOrLaunchAsync(intent.AppName, _uia, ct).ConfigureAwait(false);
                if (win is null)
                {
                    _reducer.Transition(AssistantState.AwaitingUser, $"Could not uniquely focus or launch '{intent.AppName}'.");
                    return new CommandTurnResult(false, intent, $"Could not uniquely resolve '{intent.AppName}'. If multiple windows match, please specify which one.");
                }
                _reducer.BindWindow(win);
                _reducer.Transition(AssistantState.Finished, $"Focused {win.Title}.", AssistantMode.Do);
                return new CommandTurnResult(true, intent, $"Focused {win.Title}.");
            }

            case IntentKind.RequestExport:
            {
                if (_reducer.HasConstraint(SessionConstraints.BlockExport))
                {
                    return new CommandTurnResult(false, intent,
                        "Export is currently blocked by your 'don't render' constraint. Confirm releasing that constraint and pick a fresh output destination first.");
                }
                return new CommandTurnResult(false, intent,
                    "Export requires an explicit new destination path and fresh confirmation.");
            }

            case IntentKind.Revise:
            case IntentKind.Range when intent.NeedsClarification:
            {
                _reducer.AdvanceTaskRevision(intent.RawText);
                _reducer.Transition(AssistantState.AwaitingUser, intent.ClarificationQuestion ?? "Please clarify.");
                return new CommandTurnResult(true, intent, intent.ClarificationQuestion ?? "Please clarify.");
            }

            default:
                return new CommandTurnResult(false, intent, $"Command '{intent.RawText}' requires a verified planner model or more specific target.");
        }
    }

    private async Task<CommandTurnResult> HandlePointAsync(ParsedIntent intent, CancellationToken ct)
    {
        var win = await EnsureBoundWindowAsync(ct).ConfigureAwait(false);
        if (win is null)
            return new CommandTurnResult(false, intent, "No active window bound to inspect.");

        _executor.ResumeDispatchGate();
        _reducer.Transition(AssistantState.Observing, $"Looking for '{intent.TargetQuery}'...", AssistantMode.Show);

        var obsId = _reducer.NextObservationId();
        var obs = await _uia.ObserveWindowAsync(win, obsId, ct).ConfigureAwait(false);
        if (obs is null)
            return new CommandTurnResult(false, intent, "Could not inspect the bound window.");

        var matches = MatchElements(obs.Elements, intent.TargetQuery ?? string.Empty);
        if (matches.Count == 0)
        {
            _reducer.Transition(AssistantState.AwaitingUser, $"Could not find '{intent.TargetQuery}'.");
            return new CommandTurnResult(false, intent, $"I couldn't find '{intent.TargetQuery}' in {win.Title}.", Observation: obs);
        }
        if (matches.Count > 1)
        {
            string names = string.Join(" or ", matches.Take(3).Select(m => $"\"{m.Name}\""));
            _reducer.Transition(AssistantState.AwaitingUser, $"Did you mean {names}?");
            return new CommandTurnResult(false, intent, $"Found multiple matches: {names}. Which one?", Observation: obs);
        }

        var target = matches[0];
        var snap = _reducer.GetSnapshot();
        var action = new ActionRecord(
            snap.ActiveTaskId,
            snap.TaskRevision,
            obs.ObservationId,
            _reducer.NextActionId(),
            ActionOp.Point,
            win.ProcessName,
            target.ElementId,
            null,
            null,
            new ActionPreconditions(Enabled: false, Modal: "any"),
            new ActionExpectation("visible", target.AutomationId));

        var eff = await _executor.EnqueueAsync(new EffectRequest(snap.Generation, snap.TaskRevision, action, win, target)).ConfigureAwait(false);
        if (eff.Verified)
        {
            _reducer.RecordVerifiedTarget(obs, target);
            _reducer.Transition(AssistantState.Finished, $"Pointed to '{target.Name}'.", AssistantMode.Show);
            return new CommandTurnResult(true, intent, $"Here is {target.Name} (highlighted without activating).", eff, obs);
        }

        _reducer.Transition(AssistantState.Failed, eff.Message);
        return new CommandTurnResult(false, intent, eff.Message, eff, obs);
    }

    private async Task<CommandTurnResult> HandleInvokeAsync(ParsedIntent intent, CancellationToken ct)
    {
        var win = await EnsureBoundWindowAsync(ct).ConfigureAwait(false);
        if (win is null)
            return new CommandTurnResult(false, intent, "No bound window.");

        _executor.ResumeDispatchGate();
        var snap = _reducer.GetSnapshot();
        UiElementInfo? target = null;
        UiObservation? obs = null;

        if (intent.UseLastTarget)
        {
            var last = _reducer.ResolveAnaphoricTarget();
            if (last is null || !last.Window.MatchesSameWindow(win))
            {
                _reducer.Transition(AssistantState.AwaitingUser, "No verified target in the current session.");
                return new CommandTurnResult(false, intent, "I don't have a verified target to click. Show or name the control first.");
            }
            target = last.Element;
        }
        else
        {
            var obsId = _reducer.NextObservationId();
            obs = await _uia.ObserveWindowAsync(win, obsId, ct).ConfigureAwait(false);
            if (obs is null)
                return new CommandTurnResult(false, intent, "Could not observe window.");

            var matches = MatchElements(obs.Elements, intent.TargetQuery ?? string.Empty);
            if (matches.Count == 0)
                return new CommandTurnResult(false, intent, $"Could not find '{intent.TargetQuery}'.", Observation: obs);
            if (matches.Count > 1)
            {
                string names = string.Join(" or ", matches.Take(3).Select(m => $"\"{m.Name}\""));
                return new CommandTurnResult(false, intent, $"Ambiguous target: {names}. Which one?", Observation: obs);
            }
            target = matches[0];
        }

        // Determine verification counter target if present in practice window
        string? expectTarget = target.AutomationId switch
        {
            "BtnBluePrimary" => "LblBluePrimaryCount",
            "BtnBlueSecondary" => "LblBlueSecondaryCount",
            "BtnMovingTarget" => "LblMovingTargetCount",
            _ => null
        };

        string? expectedCounterAfter = null;
        if (expectTarget is not null)
        {
            var beforeStr = await _uia.ReadElementValueOrNameAsync(win, expectTarget, ct).ConfigureAwait(false);
            if (int.TryParse(beforeStr, out int beforeInt))
                expectedCounterAfter = (beforeInt + 1).ToString();
        }

        _reducer.Transition(AssistantState.Acting, $"Clicking '{target.Name}'...", AssistantMode.Do);
        var action = new ActionRecord(
            snap.ActiveTaskId,
            snap.TaskRevision,
            obs?.ObservationId ?? snap.LastObservationId,
            _reducer.NextActionId(),
            ActionOp.Invoke,
            win.ProcessName,
            target.ElementId,
            null,
            null,
            new ActionPreconditions(Enabled: true, Modal: "none"),
            new ActionExpectation("counter_increment", expectTarget, expectedCounterAfter));

        var eff = await _executor.EnqueueAsync(new EffectRequest(snap.Generation, snap.TaskRevision, action, win, target)).ConfigureAwait(false);
        if (eff.Verified)
        {
            _reducer.Transition(AssistantState.Finished, $"Clicked '{target.Name}' (verified).", AssistantMode.Do);
            return new CommandTurnResult(true, intent, $"Clicked {target.Name} and verified the result.", eff, obs);
        }

        _reducer.Transition(eff.Cancelled ? AssistantState.Cancelled : AssistantState.Failed, eff.Message);
        return new CommandTurnResult(false, intent, eff.Message, eff, obs);
    }

    private async Task<CommandTurnResult> HandleDictationAsync(ParsedIntent intent, CancellationToken ct)
    {
        var win = await EnsureBoundWindowAsync(ct).ConfigureAwait(false);
        if (win is null)
            return new CommandTurnResult(false, intent, "No bound window to type into.");

        _executor.ResumeDispatchGate();
        var obsId = _reducer.NextObservationId();
        var obs = await _uia.ObserveWindowAsync(win, obsId, ct).ConfigureAwait(false);
        if (obs is null)
            return new CommandTurnResult(false, intent, "Could not observe window.");

        // Pick editable non-password Edit control
        var editTarget = obs.Elements.FirstOrDefault(e =>
            e.ControlType.Equals("Edit", StringComparison.OrdinalIgnoreCase) &&
            !e.IsPassword && !e.IsPrivate && e.IsEnabled);

        if (editTarget is null)
            return new CommandTurnResult(false, intent, "No safe editable text field found in the bound window.", Observation: obs);

        var snap = _reducer.GetSnapshot();
        _reducer.Transition(AssistantState.Acting, $"Typing '{intent.LiteralText}'...", AssistantMode.Do);
        var action = new ActionRecord(
            snap.ActiveTaskId,
            snap.TaskRevision,
            obs.ObservationId,
            _reducer.NextActionId(),
            ActionOp.SetValue,
            win.ProcessName,
            editTarget.ElementId,
            intent.LiteralText,
            null,
            new ActionPreconditions(Enabled: true, Modal: "none"),
            new ActionExpectation("value_contains", editTarget.AutomationId, intent.LiteralText));

        var eff = await _executor.EnqueueAsync(new EffectRequest(snap.Generation, snap.TaskRevision, action, win, editTarget)).ConfigureAwait(false);
        if (eff.Verified)
        {
            _reducer.Transition(AssistantState.Finished, $"Typed '{intent.LiteralText}' (verified).", AssistantMode.Do);
            return new CommandTurnResult(true, intent, $"Typed \"{intent.LiteralText}\" and verified the field.", eff, obs);
        }

        _reducer.Transition(eff.Cancelled ? AssistantState.Cancelled : AssistantState.Failed, eff.Message);
        return new CommandTurnResult(false, intent, eff.Message, eff, obs);
    }

    private async Task<WindowIdentity?> EnsureBoundWindowAsync(CancellationToken ct)
    {
        var bound = _reducer.GetSnapshot().BoundWindow;
        if (bound is not null) return bound;
        var fg = await _uia.GetForegroundWindowAsync(ct).ConfigureAwait(false);
        if (fg is not null) _reducer.BindWindow(fg);
        return fg;
    }

    private static readonly HashSet<string> InteractiveControlTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Button", "Edit", "CheckBox", "MenuItem", "Hyperlink", "ListItem", "TabItem", "RadioButton", "ComboBox", "Slider"
    };

    public static IReadOnlyList<UiElementInfo> MatchElements(IReadOnlyList<UiElementInfo> elements, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return Array.Empty<UiElementInfo>();
        string q = LocalIntentParser.Normalize(query);

        // Special friendly aliases for setup/practice
        if (q is "type" or "where to type" or "text input" or "input box" or "text field")
        {
            var edits = elements.Where(e =>
                e.ControlType.Equals("Edit", StringComparison.OrdinalIgnoreCase) && !e.IsPassword && !e.IsPrivate).ToList();
            if (edits.Count > 0) return edits;
        }

        var interactive = elements.Where(e => !e.IsOffscreen && InteractiveControlTypes.Contains(e.ControlType)).ToList();

        // Exact normalized name match on interactive controls wins cleanly
        var exactInteractive = interactive.Where(e => LocalIntentParser.Normalize(e.Name) == q ||
                                                      LocalIntentParser.Normalize(e.AutomationId) == q).ToList();
        if (exactInteractive.Count > 0) return exactInteractive;

        // Exact normalized name match on any element
        var exactAny = elements.Where(e => LocalIntentParser.Normalize(e.Name) == q ||
                                           LocalIntentParser.Normalize(e.AutomationId) == q).ToList();
        if (exactAny.Count > 0) return exactAny;

        // Substring match on interactive controls first (avoids matching "Blue button count" Text label!)
        var subInteractive = interactive.Where(e =>
            LocalIntentParser.Normalize(e.Name).Contains(q, StringComparison.Ordinal) ||
            LocalIntentParser.Normalize(e.AutomationId).Contains(q, StringComparison.Ordinal)).ToList();
        if (subInteractive.Count > 0) return subInteractive;

        // Fallback to any visible element
        return elements.Where(e =>
                !e.IsOffscreen &&
                (LocalIntentParser.Normalize(e.Name).Contains(q, StringComparison.Ordinal) ||
                 LocalIntentParser.Normalize(e.AutomationId).Contains(q, StringComparison.Ordinal)))
            .ToList();
    }

    public async ValueTask DisposeAsync()
    {
        await _executor.DisposeAsync().ConfigureAwait(false);
    }
}
