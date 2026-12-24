using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Kitecue.Core;
using Kitecue.Providers;
using Xunit;

namespace Kitecue.Tests.Contracts;

public sealed class DesktopProviderContractTests
{
    [Fact]
    public async Task ChatGptPlan_StreamsFunctionTools_MultiTurnFunctionCallOutput_AndDiscardsPartialCalls()
    {
        var creds = new InMemoryCredentialStore();
        // Seed a valid in-memory session record matching ChatGptPlan's Session schema
        creds.SaveSecret("chatgpt_plan_v1", JsonSerializer.Serialize(new
        {
            ClientId = "cid_1",
            Subject = "sub_1",
            Email = "user@example.test",
            Access = "tok_test",
            Refresh = "ref_test",
            IdToken = "",
            Scope = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct",
            Expires = DateTimeOffset.UtcNow.AddHours(1)
        }));

        int callNum = 0;
        string? effort = null;
        var handler = new StubHttpHandler((req, _) =>
        {
            callNum++;
            using var parsed = JsonDocument.Parse(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            effort = parsed.RootElement.GetProperty("reasoning").GetProperty("effort").GetString();
            if (callNum == 1)
            {
                string sse1 =
                    "data: {\"type\":\"response.output_item.added\",\"item\":{\"id\":\"item_1\",\"call_id\":\"call_1\",\"type\":\"function_call\",\"name\":\"inspect_window\"}}\n\n" +
                    "data: {\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"item_1\",\"delta\":\"{\\\"window_title\\\":\"}\n\n" +
                    "data: {\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"item_1\",\"delta\":\"\\\"Notepad\\\"}\"}\n\n" +
                    "data: {\"type\":\"response.function_call_arguments.done\",\"item_id\":\"item_1\",\"arguments\":\"{\\\"window_title\\\":\\\"Notepad\\\"}\"}\n\n" +
                    "data: {\"type\":\"response.completed\",\"response\":{\"model\":\"gpt-5\",\"usage\":{\"input_tokens\":40,\"output_tokens\":12,\"input_tokens_details\":{\"cached_tokens\":24}}}}\n\n";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new FragmentedStreamContent(sse1, 8) });
            }

            // Turn 2: stream ends abruptly WITHOUT response.completed -> partial tool call MUST NOT be treated as completed!
            string ssePartial =
                "data: {\"type\":\"response.output_item.added\",\"item\":{\"id\":\"item_2\",\"call_id\":\"call_2\",\"type\":\"function_call\",\"name\":\"click_element\"}}\n\n" +
                "data: {\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"item_2\",\"delta\":\"{\\\"element_id\\\"\"}\n\n";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new FragmentedStreamContent(ssePartial, 8) });
        });

        var plan = new ChatGptPlan(creds, clock: new FakeClock(), customHandler: handler) { ReasoningEffort = "low" };
        var req1 = new ProviderTurnRequest("gpt-5", PlannerPrompts.SystemInstruction,
            [
                new ProviderMessage("user", "Inspect Notepad"),
                new ProviderMessage("assistant", "", ToolCalls: [new ProviderToolCallItem("call_0", "list_windows", "{}")]),
                new ProviderMessage("tool", "[]", ToolCallId: "call_0", ToolName: "list_windows")
            ],
            Tools: DesktopToolRegistry.GetToolsForMode(AssistantMode.Do, visionCapable: false));

        var evs1 = new List<ProviderStreamEvent>();
        await foreach (var ev in plan.StreamTurnAsync(req1, TestContext.Current.CancellationToken)) evs1.Add(ev);

        // Verify payload follows SIWC Responses API rules (store=false, stream=true, function_call + function_call_output)
        var sent = JsonDocument.Parse(handler.Requests[0].Body!);
        Assert.Equal("low",effort);
        Assert.False(sent.RootElement.GetProperty("store").GetBoolean());
        Assert.True(sent.RootElement.GetProperty("stream").GetBoolean());
        var inputArr = sent.RootElement.GetProperty("input").EnumerateArray().ToList();
        Assert.Contains(inputArr, el => el.TryGetProperty("type", out var t) && t.GetString() == "function_call");
        Assert.Contains(inputArr, el => el.TryGetProperty("type", out var t) && t.GetString() == "function_call_output");

        var tc = Assert.Single(evs1, e => e.Kind == "tool_call");
        Assert.Equal("call_1", tc.ToolCallId);
        Assert.Equal("inspect_window", tc.ToolName);
        Assert.Contains(evs1, e => e.Kind == "usage" && e.PromptTokens == 40 && e.CompletionTokens == 12 && e.CachedTokens == 24);
        Assert.Contains(evs1, e => e.Kind == "done");

        // Turn 2 partial stream: zero tool_call emitted, incomplete_stream error emitted!
        var evs2 = new List<ProviderStreamEvent>();
        await foreach (var ev in plan.StreamTurnAsync(req1, TestContext.Current.CancellationToken)) evs2.Add(ev);
        Assert.DoesNotContain(evs2, e => e.Kind == "tool_call");
        Assert.Contains(evs2, e => e.Kind == "error" && e.ErrorCode == "incomplete_stream");
    }

    [Fact]
    public async Task CapabilityProber_VerifiesTwoTurnToolResultRoundTrip_AndTextOnlyDesktopControl()
    {
        var clock = new FakeClock();
        var creds = new InMemoryCredentialStore();
        creds.SaveSecret("openrouter_api_key", "or-key-test");
        var capDir = Path.Combine(Path.GetTempPath(), "kitecue_cap_multi_" + Guid.NewGuid().ToString("N")[..8]);
        var capStore = new CapabilityStore(capDir);

        int reqIdx = 0;
        var handler = new StubHttpHandler((req, _) =>
        {
            reqIdx++;
            using var doc = JsonDocument.Parse(req.Content!.ReadAsStringAsync().Result);
            var msgs = doc.RootElement.GetProperty("messages").EnumerateArray().ToList();

            // Chat probe
            if (reqIdx == 1)
            {
                string nonce = msgs[^1].GetProperty("content").GetString()!;
                string sse = $"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{nonce}\"}}}}]}}\n\ndata: [DONE]\n\n";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new FragmentedStreamContent(sse, 32) });
            }
            // Planner probe turn 1: emit tool call with nonce
            if (reqIdx == 2)
            {
                string userText = msgs[^1].GetProperty("content").GetString()!;
                int i = userText.IndexOf("KC-", StringComparison.Ordinal);
                string nonce = userText.Substring(i, 11);
                string argsJson = JsonSerializer.Serialize(new { nonce });
                string escapedArgs = JsonSerializer.Serialize(argsJson);
                string sse = $"data: {{\"choices\":[{{\"delta\":{{\"tool_calls\":[{{\"index\":0,\"id\":\"call_p1\",\"function\":{{\"name\":\"kitecue_probe_ack\",\"arguments\":{escapedArgs}}}}}]}},\"finish_reason\":\"tool_calls\"}}]}}\n\ndata: [DONE]\n\n";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new FragmentedStreamContent(sse, 64) });
            }
            // Planner probe turn 2: verify assistant tool_calls & tool message were serialized, echo confirm token
            if (reqIdx == 3)
            {
                Assert.Contains(msgs, m => m.GetProperty("role").GetString() == "assistant" && m.TryGetProperty("tool_calls", out var tcEl) && tcEl.ValueKind == JsonValueKind.Array);
                var toolMsg = msgs.Last(m => m.GetProperty("role").GetString() == "tool");
                using var toolDoc = JsonDocument.Parse(toolMsg.GetProperty("content").GetString()!);
                string confirm = toolDoc.RootElement.GetProperty("confirm").GetString()!;
                string sse = $"data: {{\"choices\":[{{\"delta\":{{\"content\":\"DONE {confirm}\"}}}}]}}\n\ndata: [DONE]\n\n";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new FragmentedStreamContent(sse, 32) });
            }
            // Vision probe returns 400 (text-only model!)
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("image input not supported") });
        });

        using var provider = new OpenRouterProvider(creds, capStore, clock, customHandler: handler);
        var resolver = new ModelCapabilityResolver(capStore, clock);
        var profile = await resolver.ProbeAllAsync(provider, "text-only/tool-model", includeVisionProbe: true, TestContext.Current.CancellationToken);

        Assert.True(profile.CanChat);
        Assert.True(profile.CanUseTools);
        Assert.False(profile.CanUseVision);
        Assert.True(profile.CanUseTools);
        Assert.Equal(CapabilityStatus.Listed, profile.DesktopControl); // Tool probes do not verify Windows effects.
    }

    [Fact]
    public async Task KitecueDesktopMcpServer_EnforcesBearerAuth_AndExposesOnlyScopedTools()
    {
        var tools = DesktopToolRegistry.GetToolsForMode(AssistantMode.Show, visionCapable: false);
        await using var mcp = new KitecueDesktopMcpServer(tools, (name, args, _) => Task.FromResult($"{{\"ran\":\"{name}\"}}"));
        mcp.Start();

        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });

        // Unauthorized request -> 401
        using var unauth = await http.PostAsync(mcp.EndpointUrl, new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}", Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        // Authorized tools/list -> returns only Show mode tools (no click_element, no shell!)
        using var req = new HttpRequestMessage(HttpMethod.Post, mcp.EndpointUrl)
        {
            Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}", Encoding.UTF8, "application/json")
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", mcp.BearerToken);
        using var resp = await http.SendAsync(req, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        string body = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("point_to_element", body);
        Assert.DoesNotContain("click_element", body);
    }

    [Fact]
    public async Task ChatGptPlan_RetriesWithLowOnEffortRejection_RemembersPerModel_AndReadsModelsReasoningLevels()
    {
        var creds = new InMemoryCredentialStore();
        creds.SaveSecret("chatgpt_plan_v1", JsonSerializer.Serialize(new
        {
            ClientId = "cid_effort",
            Subject = "sub_effort",
            Email = "user@example.test",
            Access = "tok_test",
            Refresh = "ref_test",
            IdToken = "",
            Scope = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct",
            Expires = DateTimeOffset.UtcNow.AddHours(1)
        }));
        string capDir = Path.Combine(Path.GetTempPath(), "kitecue_cap_effort_" + Guid.NewGuid().ToString("N")[..8]);
        var capStore = new CapabilityStore(capDir);

        var sentEfforts = new List<string?>();
        var handler = new StubHttpHandler((req, _) =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/models"))
            {
                string modelsJson = """
                    {"models":[{"slug":"test-effort-model","display_name":"Test Effort","visibility":"list","supported_reasoning_levels":[{"effort":"low"},{"effort":"medium"},{"effort":"high"}]}]}
                    """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(modelsJson, Encoding.UTF8, "application/json") });
            }

            using var parsed = JsonDocument.Parse(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            string? eff = parsed.RootElement.TryGetProperty("reasoning", out var rEl) && rEl.TryGetProperty("effort", out var eEl)
                ? eEl.GetString() : null;
            sentEfforts.Add(eff);

            if (eff == "none")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"error":{"message":"Unsupported value: 'none' is not supported for reasoning.effort."}}""")
                });
            }

            string okSse =
                "data: {\"type\":\"response.output_text.delta\",\"delta\":\"OK\"}\n\n" +
                "data: {\"type\":\"response.completed\",\"response\":{\"model\":\"test-effort-model\",\"usage\":{\"input_tokens\":10,\"output_tokens\":2}}}\n\n";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new FragmentedStreamContent(okSse, 16) });
        });

        var plan = new ChatGptPlan(creds, capStore, new FakeClock(), customHandler: handler);
        var models = await plan.ModelsAsync(TestContext.Current.CancellationToken);
        Assert.Single(models);
        Assert.Equal(["low", "medium", "high"], models[0].SupportedReasoningEfforts);

        // Auto resolves to "low" before probe succeeds
        Assert.Equal("low", plan.ResolveEffectiveEffort("test-effort-model", "Auto"));

        // Explicit "none" -> rejected 400 -> automatically retries once with "low" and remembers rejection!
        var req = new ProviderTurnRequest("test-effort-model", "sys", [new ProviderMessage("user", "hi")], ReasoningEffort: "none");
        var evs = new List<ProviderStreamEvent>();
        await foreach (var ev in plan.StreamTurnAsync(req, TestContext.Current.CancellationToken)) evs.Add(ev);

        Assert.Equal(["none", "low"], sentEfforts);
        Assert.Contains(evs, e => e.Kind == "text" && e.TextDelta == "OK");
        Assert.Equal(false, plan.GetCachedEffortNoneSupport("test-effort-model"));

        // Next call with "none" skips the rejected value and immediately sends "low"
        sentEfforts.Clear();
        await foreach (var _ in plan.StreamTurnAsync(req, TestContext.Current.CancellationToken)) { }
        Assert.Equal(["low"], sentEfforts);
    }

    [Fact]
    public async Task AntigravityProvider_ReportsHonestQaOnlyLimitationForTools()
    {
        var prov = new AntigravityProvider(clock: new FakeClock());
        var evs = new List<ProviderStreamEvent>();
        await foreach (var ev in prov.StreamTurnAsync(
                           new ProviderTurnRequest("gemini-2.5-flash", "sys", [new ProviderMessage("user", "click ok")],
                               Tools: DesktopToolRegistry.GetToolsForMode(AssistantMode.Do, false)),
                           TestContext.Current.CancellationToken))
            evs.Add(ev);

        Assert.Contains(evs, e => e.Kind == "error" && e.ErrorCode == "unsupported_feature");
    }
}
