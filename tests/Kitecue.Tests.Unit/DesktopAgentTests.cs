using System.Runtime.CompilerServices;
using System.Text.Json;
using Kitecue.Core;
using Xunit;

namespace Kitecue.Tests.Unit;

public sealed class DesktopAgentTests
{
    [Fact]
    public void ModeInference_DistinguishesAskShowAndDo()
    {
        Assert.Equal(AssistantMode.Show, DesktopAgentOrchestrator.InferMode("Show me where I can change this setting.", null));
        Assert.Equal(AssistantMode.Show, DesktopAgentOrchestrator.InferMode("Where is Save As?", null));
        Assert.Equal(AssistantMode.Do, DesktopAgentOrchestrator.InferMode("Open Notepad and write a professional leave application.", null));
        Assert.Equal(AssistantMode.Do, DesktopAgentOrchestrator.InferMode("Calculate 18 percent of 4,750 using Calculator.", null));
        Assert.Equal(AssistantMode.Do, DesktopAgentOrchestrator.InferMode("Make this text more professional.", null));
        Assert.Equal(AssistantMode.Do, DesktopAgentOrchestrator.InferMode("Select the second option.", null));
        Assert.Equal(AssistantMode.Do, DesktopAgentOrchestrator.InferMode("Go back to the previous window.", null));
        Assert.Equal(AssistantMode.Ask, DesktopAgentOrchestrator.InferMode("What is the capital of Japan?", null));
        Assert.Equal(AssistantMode.Ask, DesktopAgentOrchestrator.InferMode("Explain how DNS works", null));
        // Manual override takes priority
        Assert.Equal(AssistantMode.Show, DesktopAgentOrchestrator.InferMode("Click Submit", AssistantMode.Show));
    }

    [Fact]
    public void ToolRegistry_RejectsUnknownTools_UnknownArgs_OutOfRangeCoords_AndMutatingInShowMode()
    {
        Assert.False(DesktopToolRegistry.ValidateArguments("run_shell", "{}", AssistantMode.Do, true).IsValid);
        Assert.False(DesktopToolRegistry.ValidateArguments("click_element", "{\"extra\":1}", AssistantMode.Do, true).IsValid);
        Assert.False(DesktopToolRegistry.ValidateArguments("click_element", "{\"norm_x\":1.5,\"norm_y\":0.5}", AssistantMode.Do, true).IsValid);
        Assert.False(DesktopToolRegistry.ValidateArguments("click_element", "{\"element_id\":\"e1\"}", AssistantMode.Show, true).IsValid);
        Assert.False(DesktopToolRegistry.ValidateArguments("capture_window", "{}", AssistantMode.Do, visionCapable: false).IsValid);
        Assert.True(DesktopToolRegistry.ValidateArguments("point_to_element", "{\"element_id\":\"e1\"}", AssistantMode.Show, false).IsValid);
        Assert.True(DesktopToolRegistry.ValidateArguments("set_text", "{\"element_id\":\"e2\",\"text\":\"hello\"}", AssistantMode.Do, false).IsValid);
    }

    [Fact]
    public void Policy_ThreeSessionModes_AndConsequentialConfirmationGuards()
    {
        var policy = new AuthorityPolicy();
        var clock = new FakeClock();
        var reducer = new SessionReducer(clock);
        var snap = reducer.GetSnapshot();
        var notepad = new WindowIdentity(10, 100, clock.UtcNow, "Notepad", "Notes.txt - Notepad", new RectD(0, 0, 800, 600), true, false);
        var unsaved = notepad with { Title = "*Notes.txt - Notepad" };
        var mailWin = notepad with { ProcessName = "msedge", Title = "Inbox - Edge" };
        var sendBtn = new UiElementInfo("e5", "Button", "Send", "sendBtn", new RectD(10, 10, 60, 30), true, false, false, false, null, ["Invoke"], 1);
        var pwBox = new UiElementInfo("e6", "Edit", "Password", "pwd", new RectD(10, 50, 120, 30), true, false, true, true, null, ["Value"], 1);

        // 1. ViewOnly blocks routine mutations
        policy.SetPermissionMode(SessionPermissionMode.ViewOnly);
        Assert.False(policy.EvaluateDesktopTool("click_element", null, notepad, null, snap).Allowed);
        Assert.True(policy.EvaluateDesktopTool("point_to_element", null, notepad, null, snap).Allowed);

        // 2. SelectedApps allows only selected apps
        policy.SetPermissionMode(SessionPermissionMode.SelectedApps, ["Notepad"]);
        Assert.True(policy.EvaluateDesktopTool("set_text", "hi", notepad, null, snap).Allowed);
        Assert.False(policy.EvaluateDesktopTool("click_element", null, mailWin, null, snap).Allowed);

        // 3. AllowRoutineAcrossApps allows routine actions across apps without prompts...
        policy.SetPermissionMode(SessionPermissionMode.AllowRoutineAcrossApps);
        Assert.True(policy.EvaluateDesktopTool("click_element", null, mailWin, null, snap).Allowed);

        // ...but ALWAYS requires explicit confirmation for consequential actions & ALWAYS refuses password fields!
        var sendDec = policy.EvaluateDesktopTool("click_element", null, mailWin, sendBtn, snap);
        Assert.False(sendDec.Allowed);
        Assert.True(sendDec.RequiresFreshConfirmation);

        var closeUnsaved = policy.EvaluateDesktopTool("close_window", null, unsaved, null, snap);
        Assert.False(closeUnsaved.Allowed);
        Assert.True(closeUnsaved.RequiresFreshConfirmation);

        var permDel = policy.EvaluateDesktopTool("press_hotkey", "Shift+Delete", notepad, null, snap);
        Assert.False(permDel.Allowed);
        Assert.True(permDel.RequiresFreshConfirmation);

        var pwDec = policy.EvaluateDesktopTool("set_text", "secret", notepad, pwBox, snap);
        Assert.False(pwDec.Allowed);
        Assert.False(pwDec.RequiresFreshConfirmation);
    }

    [Fact]
    public void HotkeyParser_ParsesCommonShortcuts_KdenliveKeys_AndRejectsInvalidKeys()
    {
        Assert.True(DesktopAgentOrchestrator.TryParseHotkey("Ctrl+Shift+T", out var vks, out _));
        Assert.Equal([0x11, 0x10, 0x54], vks);
        Assert.True(DesktopAgentOrchestrator.TryParseHotkey("=", out var eqVks, out _));
        Assert.Equal([0xBB], eqVks);
        Assert.True(DesktopAgentOrchestrator.TryParseHotkey("(", out var lpVks, out _));
        Assert.Equal([0x10, 0x39], lpVks);
        Assert.True(DesktopAgentOrchestrator.TryParseHotkey(")", out var rpVks, out _));
        Assert.Equal([0x10, 0x30], rpVks);
        Assert.True(DesktopAgentOrchestrator.TryParseHotkey("Shift+R", out var cutVks, out _));
        Assert.Equal([0x10, 0x52], cutVks);
        Assert.False(DesktopAgentOrchestrator.TryParseHotkey("Ctrl+InvalidKeyName", out _, out _));

        // trim_video is DO mode only
        Assert.DoesNotContain(DesktopToolRegistry.GetToolsForMode(AssistantMode.Ask, true), t => t.Name == "trim_video");
        Assert.DoesNotContain(DesktopToolRegistry.GetToolsForMode(AssistantMode.Show, true), t => t.Name == "trim_video");
        Assert.Contains(DesktopToolRegistry.GetToolsForMode(AssistantMode.Do, true), t => t.Name == "trim_video");
    }

    [Fact]
    public async Task Orchestrator_BoundsRepeatedFailures_AndDetectsUnchangedState()
    {
        var clock = new FakeClock();
        var win = new WindowIdentity(55, 500, clock.UtcNow, "TestApp", "Test Window", new RectD(0, 0, 600, 400), true, false);
        var uia = new StubUia(win);
        var input = new StubInput();
        var overlay = new StubOverlay();
        var reducer = new SessionReducer(clock);
        var policy = new AuthorityPolicy();
        policy.SetPermissionMode(SessionPermissionMode.AllowRoutineAcrossApps);
        var observer = new DesktopObservationService(uia, null, overlay, reducer);
        var orchestrator = new DesktopAgentOrchestrator(
            uia, input, new StubLauncher(win), overlay, observer, policy, reducer,
            new AgentConversationMemory(), new InterruptionController(),
            () => [new MonitorInfo("M1", new RectD(0, 0, 1920, 1080), new RectD(0, 0, 1920, 1040), 96, 96, true)],
            clock);

        var caps = new ModelCapabilityProfile("stub", "m",
            CapabilityStatus.VerifiedForRole, CapabilityStatus.VerifiedForRole,
            CapabilityStatus.VerifiedForRole, CapabilityStatus.VerifiedForRole,
            CapabilityStatus.VerifiedForRole, CapabilityStatus.Unavailable,
            CapabilityStatus.VerifiedForRole, "text+tools");

        // Model keeps issuing a bad element_id -> must halt after 3 identical failures (no infinite loop!)
        var badLoopProvider = new RepeatingToolProvider("click_element", "{\"element_id\":\"e999\"}");
        var res = await orchestrator.RunTaskAsync(badLoopProvider, "m", caps, "Click missing button",
            budget: new DesktopAgentBudget(MaxActionsPerTask: 20, MaxProviderRequests: 10),
            externalCt: TestContext.Current.CancellationToken);

        Assert.False(res.Succeeded);
        Assert.Equal(DesktopAgentState.Error, res.FinalState);
        Assert.Contains("3 identical unsuccessful attempts", res.Reply);
        Assert.True(res.Metrics.ProviderRequests <= 4);
    }

    [Theory]
    [InlineData("finish_task", "{\"summary\":\"All done\",\"verified\":true}")]
    [InlineData("insert_text", "{\"element_id\":\"e2\",\"text\":\"test\"}")]
    [InlineData("set_text", "{\"element_id\":\"e2\",\"text\":\"test\"}")]
    [InlineData("insert_text", "{\"element_id\":\"missing\",\"text\":\"test\"}")]
    [InlineData("click_element", "{\"element_id\":\"e1\"}")]
    [InlineData("plain", "{}")]
    [InlineData("race", "{}")]
    [InlineData("privacy", "{}")]
    public async Task EvidenceAndCancellation(string tool, string json)
    {
        var clock = new FakeClock();
        var win = new WindowIdentity(55, 500, clock.UtcNow, "TestApp", "Test Window", new RectD(0, 0, 600, 400), true, false);
        var uia = new StubUia(win);
        var input = new StubInput();
        var overlay = new StubOverlay();
        var reducer = new SessionReducer(clock);
        var policy = new AuthorityPolicy();
        policy.SetPermissionMode(SessionPermissionMode.AllowRoutineAcrossApps);
        var observer = new DesktopObservationService(uia, null, overlay, reducer);
        var orchestrator = new DesktopAgentOrchestrator(
            uia, input, new StubLauncher(win), overlay, observer, policy, reducer,
            new AgentConversationMemory(), new InterruptionController(),
            () => [new MonitorInfo("M1", new RectD(0, 0, 1920, 1080), new RectD(0, 0, 1920, 1040), 96, 96, true)],
            clock);

        var caps = new ModelCapabilityProfile("stub", "m",
            CapabilityStatus.VerifiedForRole, CapabilityStatus.VerifiedForRole,
            CapabilityStatus.VerifiedForRole, CapabilityStatus.VerifiedForRole,
            CapabilityStatus.VerifiedForRole, CapabilityStatus.Unavailable,
            CapabilityStatus.VerifiedForRole, "text+tools");


        var scripted = new RepeatingToolProvider(tool,json);
        if (tool=="race") scripted.BeforeReply = () => orchestrator.Interruption.Stop("cancelled");
        var result = await orchestrator.RunTaskAsync(scripted, "m",caps,tool=="privacy"?"How tall is a giraffe?":"Click OK",
            budget:new DesktopAgentBudget(4,4,15),externalCt:TestContext.Current.CancellationToken);
        if(tool=="privacy")
        {
            Assert.DoesNotContain("Test Window",scripted.LastPrompt);
            Assert.DoesNotContain("Other private title",scripted.LastPrompt);
            return;
        }
        Assert.False(result.Succeeded);
        Assert.False(result.Verified);
        Assert.Equal(0,input.Typed);
        Assert.Equal(tool=="click_element"?1:0,uia.Invocations);
        if(tool=="race") Assert.True(result.Cancelled);
    }

    [Fact]
    public async Task ExpiredObservationCannotProvideStaleControlsAndNextScanRecovers()
    {
        var clock=new FakeClock();
        var window=new WindowIdentity(55,500,clock.UtcNow,"TestApp","Test",new RectD(0,0,600,400),true,false);
        using var uia=new StubUia(window);
        var observer=new DesktopObservationService(uia,null,new StubOverlay(),new SessionReducer(clock));
        var ct=TestContext.Current.CancellationToken;
        Assert.NotNull(await observer.ObserveWindowAsync(window,ct:ct));
        Assert.NotNull(observer.ResolveElement("e1"));
        uia.Timeout=true;
        Assert.Null(await observer.ObserveWindowAsync(window,ct:ct));
        Assert.Null(observer.Latest);
        Assert.Null(observer.ResolveElement("e1"));
        uia.Timeout=false;
        Assert.NotNull(await observer.ObserveWindowAsync(window,forceFresh:false,ct:ct));
        Assert.NotNull(observer.ResolveElement("e1"));
    }

    [Fact]
    public void TaskMetricsLogger_WritesSafeMetricsOnly_AndAccumulatesCachedTokens()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"kitecue_metrics_{Guid.NewGuid():N}.jsonl");
        try
        {
            var entry = new TaskMetricsEntry(
                TimestampUtc: new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero),
                Provider: "chatgpt",
                Model: "gpt-6-sol",
                Effort: "low",
                Requests: 3,
                InputTokens: 4200,
                CachedTokens: 2800,
                OutputTokens: 190,
                ModelMs: 1850.5,
                TotalMs: 2410.2,
                Actions: 2,
                Outcome: "Done");

            TaskMetricsLogger.Append(tmp, entry);
            string raw = File.ReadAllText(tmp);
            Assert.Contains("\"model\":\"gpt-6-sol\"", raw);
            Assert.Contains("\"effort\":\"low\"", raw);
            Assert.Contains("\"requests\":3", raw);
            Assert.Contains("\"inputTokens\":4200", raw);
            Assert.Contains("\"cachedTokens\":2800", raw);
            Assert.Contains("\"outputTokens\":190", raw);
            Assert.Contains("\"modelMs\":1850.5", raw);
            Assert.Contains("\"totalMs\":2410.2", raw);

            var read = TaskMetricsLogger.ReadAll(tmp);
            Assert.Single(read);
            Assert.Equal(entry, read[0]);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    [Fact]
    public async Task Orchestrator_AccumulatesCachedTokensIntoMetrics()
    {
        var clock = new FakeClock();
        var win = new WindowIdentity(55, 500, clock.UtcNow, "TestApp", "Test Window", new RectD(0, 0, 600, 400), true, false);
        using var uia = new StubUia(win);
        var reducer = new SessionReducer(clock);
        var policy = new AuthorityPolicy();
        var observer = new DesktopObservationService(uia, null, new StubOverlay(), reducer);
        var orchestrator = new DesktopAgentOrchestrator(
            uia, new StubInput(), new StubLauncher(win), new StubOverlay(), observer, policy, reducer,
            new AgentConversationMemory(), new InterruptionController(),
            () => [],
            clock);
        var caps = new ModelCapabilityProfile("stub", "m",
            CapabilityStatus.VerifiedForRole, CapabilityStatus.VerifiedForRole,
            CapabilityStatus.VerifiedForRole, CapabilityStatus.VerifiedForRole,
            CapabilityStatus.VerifiedForRole, CapabilityStatus.Unavailable,
            CapabilityStatus.VerifiedForRole, "text+tools");

        var provider = new UsageStubProvider();
        var res = await orchestrator.RunTaskAsync(provider, "m", caps, "What is 2 + 2?",
            externalCt: TestContext.Current.CancellationToken);

        Assert.True(res.Succeeded);
        Assert.Equal(1, res.Metrics.ProviderRequests);
        Assert.Equal(500, res.Metrics.PromptTokens);
        Assert.Equal(320, res.Metrics.CachedTokens);
        Assert.Equal(45, res.Metrics.CompletionTokens);
    }

    [Fact]
    public void FormatCompactObservation_ShrinksPayload_PreservesPriority_AndFullSnapshotRemainsSearchable()
    {
        var clock = new FakeClock();
        var win = new WindowIdentity(55, 500, clock.UtcNow, "Calc", "Calculator", new RectD(0, 0, 600, 400), true, false);
        var elements = new List<UiElementInfo>();
        // 40 low-priority Group containers first, then 45 high-priority Buttons -> Buttons must win priority!
        for (int i = 1; i <= 40; i++)
        {
            elements.Add(new UiElementInfo($"g{i}", "Group", $"Group {i}", $"grp_{i}", new RectD(0, i * 5, 50, 20), true, false, false, false, null, [], 2));
        }
        string longVal = new string('A', 250) + "TAIL_MARKER";
        elements.Add(new UiElementInfo("b0", "Button", "", "icon_only_btn", new RectD(10, 10, 30, 30), true, false, false, false, longVal, ["Invoke"], 1));
        for (int i = 1; i <= 44; i++)
        {
            elements.Add(new UiElementInfo($"b{i}", "Button", $"Btn {i}", $"btn_auto_{i}", new RectD(10, i * 10, 40, 20), true, false, false, false, null, ["Invoke"], 1));
        }

        var ui = new UiObservation(999, clock.UtcNow, TimeSpan.Zero, win, elements, false, null);
        string compact = DesktopObservationService.FormatCompactObservation(ui, "Full document text here", null);

        using var doc = JsonDocument.Parse(compact);
        var root = doc.RootElement;
        Assert.False(root.TryGetProperty("obsId", out _));
        Assert.Equal("Full document text here", root.GetProperty("documentText").GetString());
        Assert.Equal(85, root.GetProperty("totalElements").GetInt32());
        Assert.Equal(60, root.GetProperty("shownElements").GetInt32());
        Assert.Equal(25, root.GetProperty("omittedElements").GetInt32());
        string note = root.GetProperty("omittedNote").GetString()!;
        Assert.Contains("25", note);
        Assert.Contains("find_element", note);
        Assert.Contains("inspect_window", note);

        var shown = root.GetProperty("elements").EnumerateArray().ToList();
        Assert.Equal(60, shown.Count);
        // All 45 buttons must appear ahead of groups
        Assert.Equal(45, shown.Count(e => e.GetProperty("type").GetString() == "Button"));

        // Verify dropped fields and conditional autoId
        var iconBtn = shown.First(e => e.GetProperty("id").GetString() == "b0");
        Assert.False(iconBtn.TryGetProperty("rect", out _));
        Assert.False(iconBtn.TryGetProperty("patterns", out _));
        Assert.Equal("icon_only_btn", iconBtn.GetProperty("autoId").GetString());
        string truncatedVal = iconBtn.GetProperty("val").GetString()!;
        Assert.Equal(203, truncatedVal.Length); // 200 + "..."
        Assert.DoesNotContain("TAIL_MARKER", truncatedVal);

        var namedBtn = shown.First(e => e.GetProperty("id").GetString() == "b1");
        Assert.Equal("Btn 1", namedBtn.GetProperty("name").GetString());
        Assert.False(namedBtn.TryGetProperty("autoId", out _));

        // Full snapshot search still sees omitted elements & text beyond 200 chars!
        var snap = new ObservationSnapshot(ui, "h1", compact, DocumentText: "Full document text here");
        Assert.True(DesktopObservationService.SnapshotContainsText(snap, "TAIL_MARKER"));
        Assert.True(DesktopObservationService.SnapshotContainsText(snap, "Group 40"));
        Assert.True(DesktopObservationService.SnapshotContainsText(snap, "Full document text"));
        Assert.NotNull(ui.FindElement("g40"));
    }

    [Fact]
    public async Task Orchestrator_SendsUnchangedMarker_WhenActionScreenMatchesLastSent_WithoutMutatingEarlierMessages()
    {
        var clock = new FakeClock();
        var win = new WindowIdentity(55, 500, clock.UtcNow, "TestApp", "Test Window", new RectD(0, 0, 600, 400), true, false);
        using var uia = new StubUia(win);
        var reducer = new SessionReducer(clock);
        var policy = new AuthorityPolicy();
        policy.SetPermissionMode(SessionPermissionMode.AllowRoutineAcrossApps);
        var observer = new DesktopObservationService(uia, null, new StubOverlay(), reducer);
        var orchestrator = new DesktopAgentOrchestrator(
            uia, new StubInput(), new StubLauncher(win), new StubOverlay(), observer, policy, reducer,
            new AgentConversationMemory(), new InterruptionController(),
            () => [new MonitorInfo("M1", new RectD(0, 0, 1920, 1080), new RectD(0, 0, 1920, 1040), 96, 96, true)],
            clock);
        var caps = new ModelCapabilityProfile("stub", "m",
            CapabilityStatus.VerifiedForRole, CapabilityStatus.VerifiedForRole,
            CapabilityStatus.VerifiedForRole, CapabilityStatus.VerifiedForRole,
            CapabilityStatus.VerifiedForRole, CapabilityStatus.Unavailable,
            CapabilityStatus.VerifiedForRole, "text+tools");

        var recordedTurns = new List<List<ProviderMessage>>();
        var provider = new ScriptedTurnProvider(req =>
        {
            recordedTurns.Add(req.Messages.ToList());
            if (recordedTurns.Count == 1)
                return [new ProviderStreamEvent("tool_call", ToolCallId: "c1", ToolName: "click_element", ToolArgumentsJson: "{\"element_id\":\"e1\"}"), new ProviderStreamEvent("done")];
            return [new ProviderStreamEvent("text", TextDelta: "Done"), new ProviderStreamEvent("done")];
        });

        await orchestrator.RunTaskAsync(provider, "m", caps, "Click OK",
            budget: new DesktopAgentBudget(5, 5, 15),
            externalCt: TestContext.Current.CancellationToken);

        Assert.Equal(2, recordedTurns.Count);
        // Initial user message was NOT edited between turn 1 and turn 2 (prompt caching safe)
        Assert.Equal(recordedTurns[0][0].Text, recordedTurns[1][0].Text);
        // Tool result from click_element got {"screen":"unchanged"} because UI did not change
        var toolMsg = Assert.Single(recordedTurns[1], m => m.Role == "tool");
        Assert.Contains("""{"screen":"unchanged"}""", toolMsg.Text);
    }

    [Fact]
    public async Task Orchestrator_EffortNoneAddsPromptGuidance_EscalatesOnceOnTwoFailures_AndFallbackRetriesOnRejection()
    {
        var clock = new FakeClock();
        var win = new WindowIdentity(55, 500, clock.UtcNow, "TestApp", "Test Window", new RectD(0, 0, 600, 400), true, false);
        using var uia = new StubUia(win);
        var reducer = new SessionReducer(clock);
        var policy = new AuthorityPolicy();
        policy.SetPermissionMode(SessionPermissionMode.AllowRoutineAcrossApps);
        var observer = new DesktopObservationService(uia, null, new StubOverlay(), reducer);
        var orchestrator = new DesktopAgentOrchestrator(
            uia, new StubInput(), new StubLauncher(win), new StubOverlay(), observer, policy, reducer,
            new AgentConversationMemory(), new InterruptionController(),
            () => [new MonitorInfo("M1", new RectD(0, 0, 1920, 1080), new RectD(0, 0, 1920, 1040), 96, 96, true)],
            clock);
        var caps = new ModelCapabilityProfile("stub", "m",
            CapabilityStatus.VerifiedForRole, CapabilityStatus.VerifiedForRole,
            CapabilityStatus.VerifiedForRole, CapabilityStatus.VerifiedForRole,
            CapabilityStatus.VerifiedForRole, CapabilityStatus.Unavailable,
            CapabilityStatus.VerifiedForRole, "text+tools");

        // Part 1: effort="none" adds confirmation sentence, escalates once to "low" after 2 failures (never further!)
        var seenEfforts = new List<string?>();
        var seenPrompts = new List<string>();
        int turn = 0;
        var provider = new ScriptedTurnProvider(req =>
        {
            turn++;
            seenEfforts.Add(req.ReasoningEffort);
            seenPrompts.Add(req.SystemPrompt);
            return turn switch
            {
                1 => [new ProviderStreamEvent("tool_call", ToolCallId: "f1", ToolName: "click_element", ToolArgumentsJson: "{\"element_id\":\"e404\"}"), new ProviderStreamEvent("done")],
                2 => [new ProviderStreamEvent("tool_call", ToolCallId: "f2", ToolName: "click_element", ToolArgumentsJson: "{\"element_id\":\"e405\"}"), new ProviderStreamEvent("done")],
                3 => [new ProviderStreamEvent("tool_call", ToolCallId: "f3", ToolName: "click_element", ToolArgumentsJson: "{\"element_id\":\"e406\"}"), new ProviderStreamEvent("done")],
                _ => [new ProviderStreamEvent("text", TextDelta: "Stopped"), new ProviderStreamEvent("done")]
            };
        });

        var res = await orchestrator.RunTaskAsync(provider, "m", caps, "Click missing button",
            budget: new DesktopAgentBudget(10, 10, 15),
            externalCt: TestContext.Current.CancellationToken,
            reasoningEffort: "none");

        Assert.Equal(["none", "none", "low", "low"], seenEfforts);
        Assert.Contains("Before each action, check the latest screen data and confirm the target is the one the user asked for. If unsure, inspect again or ask.", seenPrompts[0]);
        Assert.DoesNotContain("Before each action, check the latest screen data", seenPrompts[2]);
        Assert.Equal("low", res.Metrics.EffectiveEffort);

        // Part 2: unsupported_effort error retries once with low and invokes OnEffortRejected
        string? rejectedModel = null;
        orchestrator.OnEffortRejected = (m, _) => rejectedModel = m;
        var fallbackEfforts = new List<string?>();
        var rejectProvider = new ScriptedTurnProvider(req =>
        {
            fallbackEfforts.Add(req.ReasoningEffort);
            if (req.ReasoningEffort == "none")
                return [new ProviderStreamEvent("error", ErrorCode: "unsupported_effort", ErrorMessage: "effort none rejected")];
            return [new ProviderStreamEvent("text", TextDelta: "4"), new ProviderStreamEvent("done")];
        });

        var res2 = await orchestrator.RunTaskAsync(rejectProvider, "m-no-none", caps, "What is 2 + 2?",
            externalCt: TestContext.Current.CancellationToken,
            reasoningEffort: "none");

        Assert.True(res2.Succeeded);
        Assert.Equal(["none", "low"], fallbackEfforts);
        Assert.Equal("m-no-none", rejectedModel);
    }

    [Fact]
    public async Task Orchestrator_Step4_BatchesElementIdsSafely_RejectsLateCoordClick_SkipsAfterFailure_AndReturnsScreenOnlyOnLastKeyboardAction()
    {
        var clock = new FakeClock();
        var win = new WindowIdentity(55, 500, clock.UtcNow, "Calc", "Calculator", new RectD(0, 0, 600, 400), true, false);
        using var uia = new DynamicStubUia(win);
        var input = new StubInput();
        var reducer = new SessionReducer(clock);
        var policy = new AuthorityPolicy();
        policy.SetPermissionMode(SessionPermissionMode.AllowRoutineAcrossApps);
        var observer = new DesktopObservationService(uia, null, new StubOverlay(), reducer);
        var orchestrator = new DesktopAgentOrchestrator(
            uia, input, new StubLauncher(win), new StubOverlay(), observer, policy, reducer,
            new AgentConversationMemory(), new InterruptionController(),
            () => [new MonitorInfo("M1", new RectD(0, 0, 1920, 1080), new RectD(0, 0, 1920, 1040), 96, 96, true)],
            clock);
        var caps = new ModelCapabilityProfile("stub", "m",
            CapabilityStatus.VerifiedForRole, CapabilityStatus.VerifiedForRole,
            CapabilityStatus.VerifiedForRole, CapabilityStatus.VerifiedForRole,
            CapabilityStatus.VerifiedForRole, CapabilityStatus.Unavailable,
            CapabilityStatus.VerifiedForRole, "text+tools");

        // Case 1: Positional IDs shift after action 1, yet action 2 in the SAME reply resolves from the last-sent map + ReResolveElement!
        // Plus final action + verify_action in the same reply marks the task verified!
        int turn1 = 0;
        var provider1 = new ScriptedTurnProvider(req =>
        {
            turn1++;
            if (turn1 == 1)
            {
                return
                [
                    new ProviderStreamEvent("tool_call", ToolCallId: "k1", ToolName: "click_element", ToolArgumentsJson: "{\"element_id\":\"e1\"}"),
                    new ProviderStreamEvent("tool_call", ToolCallId: "k2", ToolName: "click_element", ToolArgumentsJson: "{\"element_id\":\"e2\"}"),
                    new ProviderStreamEvent("tool_call", ToolCallId: "k3", ToolName: "verify_action", ToolArgumentsJson: "{\"expected_text\":\"855\"}"),
                    new ProviderStreamEvent("done")
                ];
            }
            return [new ProviderStreamEvent("tool_call", ToolCallId: "f1", ToolName: "finish_task", ToolArgumentsJson: "{\"summary\":\"855\",\"verified\":true}"), new ProviderStreamEvent("done")];
        });

        var res1 = await orchestrator.RunTaskAsync(provider1, "m", caps, "Click One then Equals",
            budget: new DesktopAgentBudget(10, 10, 15),
            externalCt: TestContext.Current.CancellationToken);

        Assert.True(res1.Succeeded);
        Assert.True(res1.Verified);
        Assert.Equal(["One", "Equals"], uia.InvokedNames);

        // Case 2: Multiple keyboard actions in one reply -> only the LAST returns screen observation;
        // plus failure skips remaining calls and returns 1:1 skipped outputs;
        // plus coordinate click after another action in the same reply is rejected!
        var capturedMsgs = new List<ProviderMessage>();
        int turn2 = 0;
        var provider2 = new ScriptedTurnProvider(req =>
        {
            turn2++;
            if (turn2 == 1)
            {
                return
                [
                    new ProviderStreamEvent("tool_call", ToolCallId: "hk1", ToolName: "press_hotkey", ToolArgumentsJson: "{\"keys\":\"1\"}"),
                    new ProviderStreamEvent("tool_call", ToolCallId: "hk2", ToolName: "press_hotkey", ToolArgumentsJson: "{\"keys\":\"8\"}"),
                    new ProviderStreamEvent("tool_call", ToolCallId: "coord", ToolName: "click_element", ToolArgumentsJson: "{\"norm_x\":0.5,\"norm_y\":0.5}"),
                    new ProviderStreamEvent("tool_call", ToolCallId: "after_fail", ToolName: "press_hotkey", ToolArgumentsJson: "{\"keys\":\"Enter\"}"),
                    new ProviderStreamEvent("done")
                ];
            }
            capturedMsgs.AddRange(req.Messages);
            return [new ProviderStreamEvent("text", TextDelta: "Done"), new ProviderStreamEvent("done")];
        });

        await orchestrator.RunTaskAsync(provider2, "m", caps, "Type 18 then click",
            budget: new DesktopAgentBudget(10, 10, 15),
            externalCt: TestContext.Current.CancellationToken);

        var toolOutputs = capturedMsgs.Where(m => m.Role == "tool").ToList();
        Assert.Equal(4, toolOutputs.Count); // strict 1:1 function_call_output for every call!
        // First hotkey did NOT return screen data (<UNTRUSTED_DESKTOP_OBSERVATION>)
        Assert.DoesNotContain("<UNTRUSTED_DESKTOP_OBSERVATION>", toolOutputs[0].Text);
        // Last hotkey (hk2) DID return screen data
        Assert.Contains("<UNTRUSTED_DESKTOP_OBSERVATION>", toolOutputs[1].Text);
        // Coordinate click after prior action was rejected
        Assert.Contains("Coordinate clicks cannot follow another action", toolOutputs[2].Text);
        // Trailing call after failure was skipped
        Assert.Contains("\"skipped\":true", toolOutputs[3].Text);
    }

    [Fact]
    public async Task DirectSearch_ValidatesUrlsAndQueries_ChecksPolicyAgainstBrowser_AllowsSearchInAskMode_AndVerifiesForeground()
    {
        // Validation rules: only absolute http/https, query max 200, ASK allows browser_search but NOT open_url
        Assert.True(DesktopToolRegistry.ValidateArguments("browser_search", """{"query":"weather in Mumbai"}""", AssistantMode.Ask, false).IsValid);
        Assert.False(DesktopToolRegistry.ValidateArguments("open_url", """{"url":"https://example.com"}""", AssistantMode.Ask, false).IsValid);
        Assert.True(DesktopToolRegistry.ValidateArguments("open_url", """{"url":"https://example.com/path?a=1"}""", AssistantMode.Do, false).IsValid);
        Assert.False(DesktopToolRegistry.ValidateArguments("open_url", """{"url":"file:///C:/Windows/win.ini"}""", AssistantMode.Do, false).IsValid);
        Assert.False(DesktopToolRegistry.ValidateArguments("open_url", """{"url":"javascript:alert(1)"}""", AssistantMode.Do, false).IsValid);
        Assert.False(DesktopToolRegistry.ValidateArguments("browser_search", JsonSerializer.Serialize(new { query = new string('x', 201) }), AssistantMode.Do, false).IsValid);
        Assert.Contains(DesktopToolRegistry.GetToolsForMode(AssistantMode.Ask, false), t => t.Name == "browser_search");
        Assert.DoesNotContain(DesktopToolRegistry.GetToolsForMode(AssistantMode.Ask, false), t => t.Name == "open_url");
        Assert.Equal("https://www.google.com/search?q=weather%20in%20Mumbai%20%26%20Pune", DesktopAgentOrchestrator.BuildSearchUrl("weather in Mumbai & Pune"));

        // Policy check must be against the BROWSER (msedge), NOT whatever app was open before (Notepad)!
        var clock = new FakeClock();
        var notepadWin = new WindowIdentity(10, 100, clock.UtcNow, "Notepad", "Notes.txt - Notepad", new RectD(0, 0, 800, 600), true, false);
        var edgeWin = new WindowIdentity(20, 200, clock.UtcNow, "msedge", "weather in Mumbai - Search - Microsoft Edge", new RectD(0, 0, 1200, 800), true, false);
        using var uia = new SwitchableWindowUia(notepadWin);
        var reducer = new SessionReducer(clock);
        var policy = new AuthorityPolicy();
        // Allow ONLY msedge (Notepad is NOT allowed!)
        policy.SetPermissionMode(SessionPermissionMode.SelectedApps, ["msedge"]);
        var observer = new DesktopObservationService(uia, null, new StubOverlay(), reducer);
        var orchestrator = new DesktopAgentOrchestrator(
            uia, new StubInput(), new StubLauncher(notepadWin), new StubOverlay(), observer, policy, reducer,
            new AgentConversationMemory(), new InterruptionController(), () => [], clock);
        orchestrator.GetDefaultBrowserProcessName = () => "msedge";
        string? launchedUrl = null;
        bool bringBrowserForward = true;
        orchestrator.OpenBrowserUrl = (url, _) =>
        {
            launchedUrl = url;
            if (bringBrowserForward) uia.Foreground = edgeWin;
            return Task.FromResult<WindowIdentity?>(bringBrowserForward ? edgeWin : null);
        };

        var caps = new ModelCapabilityProfile("stub", "m",
            CapabilityStatus.VerifiedForRole, CapabilityStatus.VerifiedForRole,
            CapabilityStatus.VerifiedForRole, CapabilityStatus.VerifiedForRole,
            CapabilityStatus.VerifiedForRole, CapabilityStatus.Unavailable,
            CapabilityStatus.VerifiedForRole, "text+tools");

        // 1. Browser comes to front -> allowed despite Notepad being open, sets target, verified=true
        int t1 = 0;
        var p1 = new ScriptedTurnProvider(_ =>
        {
            t1++;
            return t1 == 1
                ? [new ProviderStreamEvent("tool_call", ToolCallId: "s1", ToolName: "browser_search", ToolArgumentsJson: """{"query":"weather in Mumbai"}"""), new ProviderStreamEvent("done")]
                : [new ProviderStreamEvent("tool_call", ToolCallId: "f1", ToolName: "finish_task", ToolArgumentsJson: """{"summary":"Opened weather search.","verified":true}"""), new ProviderStreamEvent("done")];
        });
        var res1 = await orchestrator.RunTaskAsync(p1, "m", caps, "Search for the weather in Mumbai",
            externalCt: TestContext.Current.CancellationToken);
        Assert.True(res1.Succeeded);
        Assert.True(res1.Verified);
        Assert.Equal("https://www.google.com/search?q=weather%20in%20Mumbai", launchedUrl);
        Assert.Equal(edgeWin.Title, res1.TargetWindowTitle);

        // 2. Browser does NOT come to front -> NOT verified!
        uia.Foreground = notepadWin;
        bringBrowserForward = false;
        int t2 = 0;
        var p2 = new ScriptedTurnProvider(_ =>
        {
            t2++;
            return t2 == 1
                ? [new ProviderStreamEvent("tool_call", ToolCallId: "s2", ToolName: "open_url", ToolArgumentsJson: """{"url":"https://example.com"}"""), new ProviderStreamEvent("done")]
                : [new ProviderStreamEvent("tool_call", ToolCallId: "f2", ToolName: "finish_task", ToolArgumentsJson: """{"summary":"Opened.","verified":true}"""), new ProviderStreamEvent("done")];
        });
        var res2 = await orchestrator.RunTaskAsync(p2, "m", caps, "Open example.com",
            externalCt: TestContext.Current.CancellationToken);
        Assert.False(res2.Verified);

        // 3. Browser denied by policy even when Notepad IS allowed -> blocked!
        policy.SetPermissionMode(SessionPermissionMode.SelectedApps, ["Notepad"]);
        uia.Foreground = notepadWin;
        bringBrowserForward = true;
        launchedUrl = null;
        var p3 = new ScriptedTurnProvider(_ =>
            [new ProviderStreamEvent("tool_call", ToolCallId: "s3", ToolName: "browser_search", ToolArgumentsJson: """{"query":"news"}"""), new ProviderStreamEvent("done")]);
        var res3 = await orchestrator.RunTaskAsync(p3, "m", caps, "Search for news",
            externalCt: TestContext.Current.CancellationToken);
        Assert.True(res3.Paused || !res3.Succeeded);
        Assert.Null(launchedUrl);
    }

    [Fact]
    public void SpeechTranscriptFilter_DropsNonSpeechAndHallucinations_NeverDropsStopOrCancel()
    {
        // Safety commands MUST NEVER be filtered, even with low confidence or punctuation/tags around them
        Assert.Equal("Stop", SpeechTranscriptFilter.CleanAndFilter("Stop.", confidence: 0.1));
        Assert.Equal("cancel!", SpeechTranscriptFilter.CleanAndFilter("cancel!", confidence: 0.05));
        Assert.True(LocalIntentParser.IsFastStopPhrase(SpeechTranscriptFilter.CleanAndFilter("cancel!", confidence: 0.05)!));
        Assert.Equal("Stop it", SpeechTranscriptFilter.CleanAndFilter("[noise] Stop it.", confidence: 0.1));
        Assert.Equal("Pause", SpeechTranscriptFilter.CleanAndFilter("Pause.", confidence: 0.2));
        Assert.Equal("Wait", SpeechTranscriptFilter.CleanAndFilter("Wait.", confidence: 0.2));
        Assert.Equal("Mute", SpeechTranscriptFilter.CleanAndFilter("Mute", confidence: 0.2));
        Assert.Equal("Continue", SpeechTranscriptFilter.CleanAndFilter("Continue", confidence: 0.2));

        // Normal spoken commands survive cleanly (tags stripped)
        Assert.Equal("Open Calculator and calculate 18 percent of 4750",
            SpeechTranscriptFilter.CleanAndFilter("[click] Open Calculator and calculate 18 percent of 4750.", confidence: 0.85));

        // Non-speech / junk / silence hallucinations are dropped
        Assert.Null(SpeechTranscriptFilter.CleanAndFilter("[BLANK_AUDIO]"));
        Assert.Null(SpeechTranscriptFilter.CleanAndFilter("[Music]"));
        Assert.Null(SpeechTranscriptFilter.CleanAndFilter("(coughing)"));
        Assert.Null(SpeechTranscriptFilter.CleanAndFilter("*sigh*"));
        Assert.Null(SpeechTranscriptFilter.CleanAndFilter("♪ ♪"));
        Assert.Null(SpeechTranscriptFilter.CleanAndFilter("..."));
        Assert.Null(SpeechTranscriptFilter.CleanAndFilter("uh"));
        Assert.Null(SpeechTranscriptFilter.CleanAndFilter("Hmm."));
        Assert.Null(SpeechTranscriptFilter.CleanAndFilter("Thank you."));
        Assert.Null(SpeechTranscriptFilter.CleanAndFilter("Thanks for watching!"));
        Assert.Null(SpeechTranscriptFilter.CleanAndFilter("you"));
        Assert.Null(SpeechTranscriptFilter.CleanAndFilter("you you you"));
        Assert.Null(SpeechTranscriptFilter.CleanAndFilter("Subtitles by Amara.org"));
        Assert.Null(SpeechTranscriptFilter.CleanAndFilter("a"));
        Assert.Null(SpeechTranscriptFilter.CleanAndFilter("mumble word", confidence: 0.12));
    }

    [Fact]
    public async Task WebContentEditableTyping_TriesOneAlternateFocusWay_NeverPressesEnter_AndNeverDoubleTypesWhenUnsure()
    {
        var clock = new FakeClock();
        var browserWin = new WindowIdentity(77, 700, clock.UtcNow, "msedge", "Chat - Microsoft Edge", new RectD(0, 0, 1200, 800), true, false);

        // Case 1: contenteditable Group composer where center click does NOT focus,
        // so alternate way (FocusElementAsync + inset click) focuses it, TypeTextAsync runs ONCE (no Enter/Send!), and readback verifies!
        using var uia1 = new ContentEditableStubUia(browserWin, focusOnInsetClick: true, readbackWorks: true);
        var input1 = new TrackingInput(uia1);
        var reducer1 = new SessionReducer(clock);
        var policy1 = new AuthorityPolicy();
        policy1.SetPermissionMode(SessionPermissionMode.SelectedApps, ["msedge"]);
        var observer1 = new DesktopObservationService(uia1, null, new StubOverlay(), reducer1);
        var orch1 = new DesktopAgentOrchestrator(
            uia1, input1, new StubLauncher(browserWin), new StubOverlay(), observer1, policy1, reducer1,
            new AgentConversationMemory(), new InterruptionController(),
            () => [new MonitorInfo("M1", new RectD(0, 0, 1920, 1080), new RectD(0, 0, 1920, 1040), 96, 96, true)],
            clock);
        var caps = new ModelCapabilityProfile("stub", "m",
            CapabilityStatus.VerifiedForRole, CapabilityStatus.VerifiedForRole,
            CapabilityStatus.VerifiedForRole, CapabilityStatus.VerifiedForRole,
            CapabilityStatus.VerifiedForRole, CapabilityStatus.Unavailable,
            CapabilityStatus.VerifiedForRole, "text+tools");

        int t1 = 0;
        var p1 = new ScriptedTurnProvider(_ =>
        {
            t1++;
            return t1 == 1
                ? [new ProviderStreamEvent("tool_call", ToolCallId: "w1", ToolName: "set_text", ToolArgumentsJson: """{"element_id":"e1","text":"hello team"}"""), new ProviderStreamEvent("done")]
                : [new ProviderStreamEvent("tool_call", ToolCallId: "f1", ToolName: "finish_task", ToolArgumentsJson: """{"summary":"Typed hello team.","verified":true}"""), new ProviderStreamEvent("done")];
        });
        var res1 = await orch1.RunTaskAsync(p1, "m", caps, "Type hello team in the chat box",
            externalCt: TestContext.Current.CancellationToken);

        Assert.True(res1.Succeeded);
        Assert.True(res1.Verified);
        Assert.Equal(1, uia1.FocusElementCalls); // alternate focus way was used!
        Assert.Equal(["hello team"], input1.TypedTexts); // typed ONCE
        Assert.DoesNotContain(input1.HotkeysSent, hk => hk.Contains((ushort)0x0D)); // NEVER pressed Enter!

        // Case 2: Readback unavailable after typing -> NEVER types twice, reports do_not_retype=true
        using var uia2 = new ContentEditableStubUia(browserWin, focusOnInsetClick: true, readbackWorks: false);
        var input2 = new TrackingInput(uia2);
        var reducer2 = new SessionReducer(clock);
        var observer2 = new DesktopObservationService(uia2, null, new StubOverlay(), reducer2);
        var orch2 = new DesktopAgentOrchestrator(
            uia2, input2, new StubLauncher(browserWin), new StubOverlay(), observer2, policy1, reducer2,
            new AgentConversationMemory(), new InterruptionController(),
            () => [new MonitorInfo("M1", new RectD(0, 0, 1920, 1080), new RectD(0, 0, 1920, 1040), 96, 96, true)],
            clock);
        string? secondTurnToolResult = null;
        int t2 = 0;
        var p2 = new ScriptedTurnProvider(req =>
        {
            t2++;
            if (t2 == 1)
                return [new ProviderStreamEvent("tool_call", ToolCallId: "w2", ToolName: "set_text", ToolArgumentsJson: """{"element_id":"e1","text":"hello once"}"""), new ProviderStreamEvent("done")];
            secondTurnToolResult = req.Messages.Last(m => m.Role == "tool").Text;
            return [new ProviderStreamEvent("text", TextDelta: "Typed once; readback unavailable."), new ProviderStreamEvent("done")];
        });
        await orch2.RunTaskAsync(p2, "m", caps, "Type hello once",
            externalCt: TestContext.Current.CancellationToken);

        Assert.Equal(["hello once"], input2.TypedTexts); // typed ONCE, never twice!
        Assert.NotNull(secondTurnToolResult);
        Assert.Contains("\"do_not_retype\":true", secondTurnToolResult!);

        // Case 3: Both focus ways fail -> ZERO typing performed, explains why!
        using var uia3 = new ContentEditableStubUia(browserWin, focusOnInsetClick: false, readbackWorks: true);
        var input3 = new TrackingInput(uia3);
        var reducer3 = new SessionReducer(clock);
        var observer3 = new DesktopObservationService(uia3, null, new StubOverlay(), reducer3);
        var orch3 = new DesktopAgentOrchestrator(
            uia3, input3, new StubLauncher(browserWin), new StubOverlay(), observer3, policy1, reducer3,
            new AgentConversationMemory(), new InterruptionController(),
            () => [new MonitorInfo("M1", new RectD(0, 0, 1920, 1080), new RectD(0, 0, 1920, 1040), 96, 96, true)],
            clock);
        string? failToolResult = null;
        int t3 = 0;
        var p3 = new ScriptedTurnProvider(req =>
        {
            t3++;
            if (t3 == 1)
                return [new ProviderStreamEvent("tool_call", ToolCallId: "w3", ToolName: "set_text", ToolArgumentsJson: """{"element_id":"e1","text":"never typed"}"""), new ProviderStreamEvent("done")];
            failToolResult = req.Messages.Last(m => m.Role == "tool").Text;
            return [new ProviderStreamEvent("text", TextDelta: "Could not focus."), new ProviderStreamEvent("done")];
        });
        await orch3.RunTaskAsync(p3, "m", caps, "Type never typed",
            externalCt: TestContext.Current.CancellationToken);

        Assert.Empty(input3.TypedTexts);
        Assert.Equal(1, uia3.FocusElementCalls);
        Assert.NotNull(failToolResult);
        Assert.Contains("Could not confirm keyboard focus", failToolResult!);
    }

    private sealed class ContentEditableStubUia(WindowIdentity win, bool focusOnInsetClick, bool readbackWorks) : IUiaBroker
    {
        public bool IsFocused { get; set; }
        public int FocusElementCalls { get; private set; }
        public string Buffer { get; set; } = "";
        public Task<WindowIdentity?> GetForegroundWindowAsync(CancellationToken ct) => Task.FromResult<WindowIdentity?>(win);
        public Task<IReadOnlyList<WindowIdentity>> ListTopLevelWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowIdentity>>([win]);
        public Task<UiObservation?> ObserveWindowAsync(WindowIdentity w, long id, CancellationToken ct) =>
            Task.FromResult<UiObservation?>(new UiObservation(id, DateTimeOffset.UtcNow, TimeSpan.Zero, w,
                [new UiElementInfo("e1", "Group", IsFocused ? "" : "Message chat", "prompt-textarea", new RectD(100, 650, 800, 60), true, false, false, false, Buffer, ["Text"], 1)], false, null));
        public Task<bool> InvokeAsync(WindowIdentity w, UiElementInfo t, CancellationToken ct) => Task.FromResult(false);
        public Task<bool> FocusElementAsync(WindowIdentity w, UiElementInfo t, CancellationToken ct) { FocusElementCalls++; return Task.FromResult(true); }
        public Task<bool> HasEditableFocusAsync(WindowIdentity w, UiElementInfo t, CancellationToken ct) => Task.FromResult(IsFocused);
        public Task<bool> SetValueAsync(WindowIdentity w, UiElementInfo t, string v, CancellationToken ct) => Task.FromResult(false);
        public Task<bool> ToggleAsync(WindowIdentity w, UiElementInfo t, CancellationToken ct) => Task.FromResult(false);
        public Task<bool> SelectAsync(WindowIdentity w, UiElementInfo t, CancellationToken ct) => Task.FromResult(false);
        public Task<bool> ScrollAsync(WindowIdentity w, UiElementInfo t, int v, CancellationToken ct) => Task.FromResult(false);
        public Task<string?> ReadElementValueOrNameAsync(WindowIdentity w, string a, CancellationToken ct) => Task.FromResult<string?>(readbackWorks ? Buffer : null);
        public Task<string?> ReadDocumentTextAsync(WindowIdentity w, UiElementInfo? t, CancellationToken ct) => Task.FromResult<string?>(readbackWorks ? Buffer : null);
        public Task<bool> FocusWindowAsync(WindowIdentity w, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> HitTestPointBelongsToWindowAsync(PointD p, WindowIdentity w, CancellationToken ct) => Task.FromResult(true);
        public void OnClickAt(PointD p)
        {
            // Center click (x=500) fails to focus; inset click (x < 200) succeeds if focusOnInsetClick is true!
            if (focusOnInsetClick && p.X < 200) IsFocused = true;
        }
        public void Dispose() { }
    }

    private sealed class TrackingInput(ContentEditableStubUia uia) : IInput
    {
        public List<string> TypedTexts { get; } = [];
        public List<ushort[]> HotkeysSent { get; } = [];
        public Task<bool> ClickAsync(PointD p, CancellationToken ct) { uia.OnClickAt(p); return Task.FromResult(true); }
        public Task<bool> TypeTextAsync(string t, CancellationToken ct) { TypedTexts.Add(t); uia.Buffer += t; return Task.FromResult(true); }
        public Task<bool> SendHotkeyAsync(IReadOnlyList<ushort> k, CancellationToken ct) { HotkeysSent.Add(k.ToArray()); return Task.FromResult(true); }
        public void ReleaseAllOwnedInput() { }
    }

    private sealed class SwitchableWindowUia(WindowIdentity initial) : IUiaBroker
    {
        public WindowIdentity Foreground { get; set; } = initial;
        public Task<WindowIdentity?> GetForegroundWindowAsync(CancellationToken ct) => Task.FromResult<WindowIdentity?>(Foreground);
        public Task<IReadOnlyList<WindowIdentity>> ListTopLevelWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowIdentity>>([Foreground]);
        public Task<UiObservation?> ObserveWindowAsync(WindowIdentity w, long id, CancellationToken ct) =>
            Task.FromResult<UiObservation?>(new UiObservation(id, DateTimeOffset.UtcNow, TimeSpan.Zero, w,
                [new UiElementInfo("e1", "Text", w.Title, "title", new RectD(10, 10, 400, 30), true, false, false, false, w.Title, [], 1)], false, null));
        public Task<bool> InvokeAsync(WindowIdentity w, UiElementInfo t, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> SetValueAsync(WindowIdentity w, UiElementInfo t, string v, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> ToggleAsync(WindowIdentity w, UiElementInfo t, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> SelectAsync(WindowIdentity w, UiElementInfo t, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> ScrollAsync(WindowIdentity w, UiElementInfo t, int v, CancellationToken ct) => Task.FromResult(true);
        public Task<string?> ReadElementValueOrNameAsync(WindowIdentity w, string a, CancellationToken ct) => Task.FromResult<string?>(w.Title);
        public Task<bool> FocusWindowAsync(WindowIdentity w, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> HitTestPointBelongsToWindowAsync(PointD p, WindowIdentity w, CancellationToken ct) => Task.FromResult(true);
        public void Dispose() { }
    }

    private sealed class DynamicStubUia(WindowIdentity win) : IUiaBroker
    {
        public List<string> InvokedNames { get; } = [];
        private bool _shifted;
        private bool _hasResult;

        public Task<WindowIdentity?> GetForegroundWindowAsync(CancellationToken ct) => Task.FromResult<WindowIdentity?>(win);
        public Task<IReadOnlyList<WindowIdentity>> ListTopLevelWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowIdentity>>([win]);
        public Task<UiObservation?> ObserveWindowAsync(WindowIdentity w, long id, CancellationToken ct)
        {
            var els = new List<UiElementInfo>();
            if (_shifted)
            {
                // Insert an extra leading element so positional IDs shift (Equals moves from e2 -> e3!)
                els.Add(new UiElementInfo("e1", "Text", "Display", "display", new RectD(10, 10, 200, 30), true, false, false, false, _hasResult ? "855" : "1", [], 1));
                els.Add(new UiElementInfo("e2", "Button", "One", "num1Button", new RectD(20, 60, 40, 30), true, false, false, false, null, ["Invoke"], 1));
                els.Add(new UiElementInfo("e3", "Button", "Equals", "equalButton", new RectD(70, 60, 40, 30), true, false, false, false, null, ["Invoke"], 1));
            }
            else
            {
                els.Add(new UiElementInfo("e1", "Button", "One", "num1Button", new RectD(20, 60, 40, 30), true, false, false, false, null, ["Invoke"], 1));
                els.Add(new UiElementInfo("e2", "Button", "Equals", "equalButton", new RectD(70, 60, 40, 30), true, false, false, false, null, ["Invoke"], 1));
            }
            return Task.FromResult<UiObservation?>(new UiObservation(id, DateTimeOffset.UtcNow, TimeSpan.Zero, w, els, false, null));
        }

        public Task<bool> InvokeAsync(WindowIdentity w, UiElementInfo t, CancellationToken ct)
        {
            InvokedNames.Add(t.Name);
            if (t.Name == "One") _shifted = true;
            if (t.Name == "Equals") _hasResult = true;
            return Task.FromResult(true);
        }
        public Task<bool> SetValueAsync(WindowIdentity w, UiElementInfo t, string v, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> ToggleAsync(WindowIdentity w, UiElementInfo t, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> SelectAsync(WindowIdentity w, UiElementInfo t, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> ScrollAsync(WindowIdentity w, UiElementInfo t, int v, CancellationToken ct) => Task.FromResult(true);
        public Task<string?> ReadElementValueOrNameAsync(WindowIdentity w, string a, CancellationToken ct) => Task.FromResult<string?>(_hasResult ? "855" : "1");
        public Task<bool> FocusWindowAsync(WindowIdentity w, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> HitTestPointBelongsToWindowAsync(PointD p, WindowIdentity w, CancellationToken ct) => Task.FromResult(true);
        public void Dispose() { }
    }

    private sealed class ScriptedTurnProvider(Func<ProviderTurnRequest, IEnumerable<ProviderStreamEvent>> handler) : IModelProvider
    {
        public string ProviderId => "stub";
        public string DisplayName => "Stub";
        public Task<IReadOnlyList<ProviderModelInfo>> ListModelsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderModelInfo>>([]);
        public Task<CapabilityProbeResult> ProbeCapabilityAsync(string m, ModelRole r, CancellationToken ct) => Task.FromResult(new CapabilityProbeResult(r, CapabilityStatus.VerifiedForRole, "ok", 1));
        public async IAsyncEnumerable<ProviderStreamEvent> StreamTurnAsync(ProviderTurnRequest r, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            foreach (var ev in handler(r)) yield return ev;
        }
    }

    private sealed class UsageStubProvider : IModelProvider
    {
        public string ProviderId => "stub";
        public string DisplayName => "Stub";
        public Task<IReadOnlyList<ProviderModelInfo>> ListModelsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderModelInfo>>([]);
        public Task<CapabilityProbeResult> ProbeCapabilityAsync(string m, ModelRole r, CancellationToken ct) => Task.FromResult(new CapabilityProbeResult(r, CapabilityStatus.VerifiedForRole, "ok", 1));
        public async IAsyncEnumerable<ProviderStreamEvent> StreamTurnAsync(ProviderTurnRequest r, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            yield return new ProviderStreamEvent("text", TextDelta: "4");
            yield return new ProviderStreamEvent("usage", PromptTokens: 500, CompletionTokens: 45, CachedTokens: 320);
            yield return new ProviderStreamEvent("done");
        }
    }

    private sealed class StubUia(WindowIdentity win) : IUiaBroker
    {
        public Task<WindowIdentity?> GetForegroundWindowAsync(CancellationToken ct) => Task.FromResult<WindowIdentity?>(win);
        public Task<IReadOnlyList<WindowIdentity>> ListTopLevelWindowsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WindowIdentity>>([win,win with { Title="Other private title" }]);
        public bool Timeout;
        public Task<UiObservation?> ObserveWindowAsync(WindowIdentity w, long id, CancellationToken ct) =>
            Timeout ? throw new TimeoutException() : Task.FromResult<UiObservation?>(new UiObservation(id, DateTimeOffset.UtcNow, TimeSpan.Zero, w,
                [new UiElementInfo("e1", "Button", "OK", "okBtn", new RectD(20, 20, 80, 30), true, false, false, false, null, ["Invoke"], 1),
                 new UiElementInfo("e2","Edit","Fixture","edit",new RectD(40,60,100,30),true,false,false,false,"",["Value"],1)], false, null));
        public int Invocations;
        public Task<bool> InvokeAsync(WindowIdentity w, UiElementInfo t, CancellationToken ct) { Invocations++; return Task.FromResult(true); }
        public Task<bool> SetValueAsync(WindowIdentity w, UiElementInfo t, string v, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> ToggleAsync(WindowIdentity w, UiElementInfo t, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> SelectAsync(WindowIdentity w, UiElementInfo t, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> ScrollAsync(WindowIdentity w, UiElementInfo t, int v, CancellationToken ct) => Task.FromResult(true);
        public Task<string?> ReadElementValueOrNameAsync(WindowIdentity w, string a, CancellationToken ct) => Task.FromResult<string?>("OK");
        public Task<bool> FocusWindowAsync(WindowIdentity w, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> HitTestPointBelongsToWindowAsync(PointD p, WindowIdentity w, CancellationToken ct) => Task.FromResult(false);
        public void Dispose() { }
    }

    private sealed class StubInput : IInput
    {
        public Task<bool> ClickAsync(PointD p, CancellationToken ct) => Task.FromResult(true);
        public int Typed;
        public Task<bool> TypeTextAsync(string t, CancellationToken ct) { Typed++; return Task.FromResult(true); }
        public Task<bool> SendHotkeyAsync(IReadOnlyList<ushort> k, CancellationToken ct) => Task.FromResult(true);
        public void ReleaseAllOwnedInput() { }
    }

    private sealed class StubOverlay : IOverlayPresenter
    {
        public void ShowHighlight(RectD r, string l, bool a, PointerSpeed s) { }
        public void PulseTarget(RectD r, string l) { }
        public void ClearAnnotations() { }
        public IReadOnlyList<RectD> GetOverlayBoundsPx() => [];
    }

    private sealed class StubLauncher(WindowIdentity win) : IAppLauncher
    {
        public IReadOnlyList<InstalledApp> DiscoverApps() => [];
        public Task<WindowIdentity?> FocusOrLaunchAsync(string q, IUiaBroker u, CancellationToken ct) => Task.FromResult<WindowIdentity?>(win);
    }

    private sealed class RepeatingToolProvider(string name, string args) : IModelProvider
    {
        private int _n;
        public Action? BeforeReply;
        public string LastPrompt = "";
        public string ProviderId => "stub";
        public string DisplayName => "Stub";
        public Task<IReadOnlyList<ProviderModelInfo>> ListModelsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProviderModelInfo>>([]);
        public Task<CapabilityProbeResult> ProbeCapabilityAsync(string m, ModelRole r, CancellationToken ct) => Task.FromResult(new CapabilityProbeResult(r, CapabilityStatus.VerifiedForRole, "ok", 1));
        public async IAsyncEnumerable<ProviderStreamEvent> StreamTurnAsync(ProviderTurnRequest r, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            LastPrompt = string.Join(" ", r.Messages.Select(m=>m.Text));
            BeforeReply?.Invoke();
            if(name is "privacy" or "plain") yield return new ProviderStreamEvent("text", TextDelta:"All done");
            else if(name=="race") yield return new ProviderStreamEvent("tool_call",ToolCallId:"r",ToolName:"click_element",ToolArgumentsJson:"{\"element_id\":\"e1\"}");
            else if(name=="click_element" && _n>0 && args.Contains("\"e1\""))
                yield return new ProviderStreamEvent("tool_call",ToolCallId:"end",ToolName:"finish_task",ToolArgumentsJson:"{\"summary\":\"OK\",\"verified\":true}");
            else yield return new ProviderStreamEvent("tool_call", ToolCallId: $"c{++_n}", ToolName: name, ToolArgumentsJson: args);
            yield return new ProviderStreamEvent("done");
        }
    }
}
