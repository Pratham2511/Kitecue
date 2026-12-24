using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kitecue.Core;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Kitecue.Providers;

public sealed record PlanModel(string Id, string Label, IReadOnlyList<string>? SupportedReasoningEfforts = null)
{
    public override string ToString() => Label;
}

/// <summary>
/// Official Sign in with ChatGPT (SIWC) subscription provider using POST https://api.openai.com/v1/responses
/// with store=false, stream=true, client-side function tools, and multi-turn function_call / function_call_output.
/// Never assumes native computer-use or Skydive backend access.
/// </summary>
public sealed class ChatGptPlan : IModelProvider
{
    private const string Issuer = "https://auth.openai.com";
    private const string Resource = "https://api.openai.com/v1";
    private const string Dynamic = "dynamic_agent_client";
    private const string Slot = "chatgpt_plan_v1";
    private static readonly HttpClient SharedClient = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(60) };
    private static readonly SemaphoreSlim Serial = new(1);

    private readonly ICredentialStore _store;
    private readonly CapabilityStore? _capabilities;
    private readonly IClock _clock;
    private readonly HttpClient _http;
    private readonly SessionUsageTracker _usage;

    public ChatGptPlan(
        ICredentialStore store,
        CapabilityStore? capabilities = null,
        IClock? clock = null,
        SessionUsageTracker? usage = null,
        HttpMessageHandler? customHandler = null)
    {
        _store = store;
        _capabilities = capabilities;
        _clock = clock ?? new SystemClock();
        _usage = usage ?? new SessionUsageTracker();
        _http = customHandler is not null
            ? new HttpClient(customHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(60) }
            : SharedClient;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> EffortNoneMemory =
        new(StringComparer.OrdinalIgnoreCase);

    public string? ReasoningEffort { get; set; }
    public string ProviderId => "chatgpt";
    public string DisplayName => "ChatGPT Subscription";
    public SessionUsageTracker Usage => _usage;

    private CapabilityCacheKey ModelKey(string modelId) =>
        new(ProviderId, AccountHash, "chatgpt", modelId, "/v1/responses", "v1");

    public bool? GetCachedEffortNoneSupport(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return null;
        if (EffortNoneMemory.TryGetValue(modelId, out bool mem)) return mem;
        return _capabilities?.GetSupportsEffortNone(ModelKey(modelId));
    }

    public void RememberEffortNoneSupport(string modelId, bool supported, IReadOnlyList<string>? supportedLevels = null)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return;
        EffortNoneMemory[modelId] = supported;
        _capabilities?.SetReasoningSupport(ModelKey(modelId), supported, supportedLevels, _clock.UtcNow);
    }

    public string ResolveEffectiveEffort(string modelId, string? requestedEffort)
    {
        string norm = (requestedEffort ?? "auto").Trim().ToLowerInvariant();
        if (norm is "none" or "low" or "medium" or "high")
        {
            if (norm == "none" && GetCachedEffortNoneSupport(modelId) == false)
                return "low";
            return norm;
        }
        // Auto (or legacy "balanced"): use "none" if this model accepted it, otherwise "low"
        return GetCachedEffortNoneSupport(modelId) == true ? "none" : "low";
    }

    private sealed record Session(string ClientId, string Subject, string Email, string Access, string Refresh,
        string IdToken, string Scope, DateTimeOffset Expires)
    {
        public bool Allowed => Scope.Split(' ').Contains("chatgpt.tokens.use.direct") && Scope.Split(' ').Contains("resource.invoke");
        public override string ToString() => "ChatGPT session";
    }

    private Session? Saved => _store.ReadSecret(Slot) is { } raw ? JsonSerializer.Deserialize<Session>(raw) : null;
    private void Save(Session s) => _store.SaveSecret(Slot, JsonSerializer.Serialize(s));
    public bool Connected => Saved is { Allowed: true, Access.Length: > 0 };
    public string AccountHash => CapabilityStore.ComputeAccountHash(Saved?.Subject ?? "none", "chatgpt");

    public string Status => Saved switch
    {
        null or { Access.Length: 0 } => "Sign in to use your eligible ChatGPT plan.",
        { Allowed: false } => "Signed in without plan access. Enable Kitecue in ChatGPT settings, then reconnect.",
        var s => "Connected to " + (s.Email.Length > 0 ? s.Email : "ChatGPT") + ". Check capabilities to verify desktop control."
    };

    private static string NewRandom() => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
    private static string Field(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    public Task SignInAsync(bool newAccount, CancellationToken ct) =>
        AuthorizeAsync(newAccount, url =>
        {
            using var browser = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }, ct);

    internal async Task AuthorizeAsync(bool newAccount, Action<string> openBrowser, CancellationToken ct)
    {
        await Serial.WaitAsync(ct);
        try
        {
            var previous = Saved;
            if (newAccount && previous is { Access.Length: > 0 }) throw new InvalidOperationException("Disconnect first to change accounts.");
            var prior = newAccount ? null : previous;
            var host = _store.ReadSecret("chatgpt_host") ?? "urn:uuid:" + Guid.NewGuid().ToString("D");
            _store.SaveSecret("chatgpt_host", host);
            using var listener = new HttpListener();
            for (int i = 0; i < 8; i++)
            {
                int port;
                using (var reservation = new TcpListener(IPAddress.Loopback, 0))
                {
                    reservation.Start();
                    port = ((IPEndPoint)reservation.LocalEndpoint).Port;
                }
                listener.Prefixes.Clear();
                listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                try { listener.Start(); break; }
                catch (HttpListenerException) when (i < 7) { }
            }
            var callback = listener.Prefixes.Single() + "auth/callback";
            string nonce = NewRandom(), verifier = NewRandom(), state = NewRandom();
            var fields = new Dictionary<string, string>
            {
                ["client_id"] = prior?.ClientId ?? Dynamic, ["response_type"] = "code", ["redirect_uri"] = callback,
                ["scope"] = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct",
                ["resource"] = Resource, ["ext_agent_host_id"] = host, ["state"] = state, ["nonce"] = nonce,
                ["code_challenge_method"] = "S256",
                ["code_challenge"] = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
            };
            if (prior == null) fields["agent_name_hint"] = "Kitecue";
            using var encoded = new FormUrlEncodedContent(fields);
            string url = Issuer + "/api/accounts/authorize?" + await encoded.ReadAsStringAsync(ct);
            openBrowser(url);
            while (true)
            {
                var context = await listener.GetContextAsync().WaitAsync(ct);
                var request = context.Request;
                var query = request.QueryString;
                using var response = context.Response;
                if (request.HttpMethod != "GET" || request.Url?.GetLeftPart(UriPartial.Path) != callback ||
                    !IPAddress.IsLoopback(request.RemoteEndPoint.Address) || query["state"] != state)
                {
                    response.StatusCode = 400;
                    continue;
                }
                response.Headers["Cache-Control"] = "no-store";
                response.Headers["Referrer-Policy"] = "no-referrer";
                response.ContentType = "text/plain; charset=utf-8";
                response.Close(Encoding.UTF8.GetBytes("Return to Kitecue to check sign-in. You can close this tab."), false);
                if (query["error"] != null) throw new InvalidOperationException("ChatGPT sign-in declined. Check access in ChatGPT settings.");
                var id = query["client_id"] ?? prior?.ClientId;
                if (string.IsNullOrWhiteSpace(id) || id == Dynamic || (prior != null && prior.ClientId != id) ||
                    string.IsNullOrEmpty(query["code"])) throw new InvalidOperationException("Incomplete ChatGPT registration. Sign in again.");
                await ExchangeAsync(id, prior, nonce, new()
                {
                    ["grant_type"] = "authorization_code", ["code"] = query["code"]!,
                    ["code_verifier"] = verifier, ["redirect_uri"] = callback
                }, ct);
                return;
            }
        }
        finally { Serial.Release(); }
    }

    internal static async Task<(string Subject, string Email)> ValidateAsync(string token, string client, string? nonce, string jwks)
    {
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = Issuer, ValidAudience = client, ValidateIssuer = true, ValidateAudience = true,
            ValidateLifetime = true, RequireExpirationTime = true, RequireSignedTokens = true, ValidateIssuerSigningKey = true,
            IssuerSigningKeys = new JsonWebKeySet(jwks).GetSigningKeys(), ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            ClockSkew = TimeSpan.FromSeconds(30), IgnoreTrailingSlashWhenValidatingAudience = false
        });
        if (!result.IsValid || result.SecurityToken is not JsonWebToken jwt || string.IsNullOrEmpty(jwt.Subject) ||
            (nonce != null && (!jwt.TryGetPayloadValue<string>("nonce", out var actual) || actual != nonce)))
            throw new InvalidOperationException("Unable to verify ChatGPT identity. Sign in again.");
        return (jwt.Subject, jwt.TryGetPayloadValue<string>("email", out var email) ? email : "");
    }

    private async Task<Session> ExchangeAsync(string id, Session? prior, string? nonce, Dictionary<string, string> fields, CancellationToken ct)
    {
        fields["client_id"] = id;
        fields["resource"] = Resource;
        using var response = await _http.PostAsync(Issuer + "/api/accounts/oauth/token", new FormUrlEncodedContent(fields), ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException("ChatGPT authorization expired or was rejected. Reconnect in Models.");
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        string token = Field(json, "id_token"), subject = prior?.Subject ?? "", email = prior?.Email ?? "";
        if (nonce != null || token.Length > 0)
        {
            (subject, email) = await ValidateAsync(token, id, nonce, await _http.GetStringAsync(Issuer + "/.well-known/jwks.json", ct));
            if (prior != null && prior.Subject != subject) throw new InvalidOperationException("ChatGPT account changed. Disconnect before switching.");
        }
        string access = Field(json, "access_token"), refresh = Field(json, "refresh_token"), scope = Field(json, "scope");
        if (access.Length == 0 || string.IsNullOrEmpty(subject)) throw new InvalidOperationException("ChatGPT did not provide a complete session.");
        var updated = new Session(id, subject, email, access, refresh.Length > 0 ? refresh : nonce == null ? prior!.Refresh : "",
            token.Length > 0 ? token : prior?.IdToken ?? "", scope.Length > 0 ? scope : nonce == null ? prior!.Scope : "",
            DateTimeOffset.UtcNow.AddSeconds(json.TryGetProperty("expires_in", out var ttl) ? ttl.GetInt64() : 300));
        Save(updated);
        return updated;
    }

    public async Task<bool> DisconnectAsync(CancellationToken ct)
    {
        await Serial.WaitAsync(ct);
        try
        {
            var s = Saved;
            if (s == null) return true;
            try
            {
                if (s.Refresh.Length == 0) return false;
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        using var r = await _http.PostAsync(Issuer + "/api/accounts/oauth/revoke",
                            new FormUrlEncodedContent(new Dictionary<string, string>
                            {
                                ["token"] = s.Refresh, ["token_type_hint"] = "refresh_token", ["client_id"] = s.ClientId
                            }), ct);
                        if ((int)r.StatusCode < 500) return r.IsSuccessStatusCode;
                    }
                    catch (HttpRequestException) { }
                    await Task.Delay(400, ct);
                }
                return false;
            }
            finally { Save(s with { Access = "", Refresh = "", Scope = "", IdToken = "", Email = "" }); }
        }
        finally { Serial.Release(); }
    }

    private async Task<string> GetFreshAccessTokenAsync(CancellationToken ct)
    {
        await Serial.WaitAsync(ct);
        try
        {
            var s = Saved;
            if (s == null || !s.Allowed) throw new InvalidOperationException(Status);
            if (s.Expires < DateTimeOffset.UtcNow.AddMinutes(1))
            {
                if (s.Refresh.Length == 0) throw new InvalidOperationException("Sign in to ChatGPT again.");
                s = await ExchangeAsync(s.ClientId, s, null, new() { ["grant_type"] = "refresh_token", ["refresh_token"] = s.Refresh }, ct);
                if (!s.Allowed) throw new InvalidOperationException(Status);
            }
            return s.Access;
        }
        finally { Serial.Release(); }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        string access = await GetFreshAccessTokenAsync(ct);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.IsSuccessStatusCode) return response;
        string body = "";
        try { body = await response.Content.ReadAsStringAsync(ct); } catch { }
        var status = response.StatusCode;
        response.Dispose();
        throw new InvalidOperationException(ClassifySiwcError(status, body).Message);
    }

    public static (string ErrorCode, string Message) ClassifySiwcError(HttpStatusCode status, string body)
    {
        string lower = body.ToLowerInvariant();
        if (lower.Contains("subscription_sharing_unsupported_capability"))
            return ("unsupported_feature", "This ChatGPT subscription preview does not support the requested capability or input for this model (400).");
        if (lower.Contains("subscription_sharing_route_not_supported"))
            return ("forbidden", "This endpoint route is not supported for ChatGPT subscription sharing (403).");
        if (lower.Contains("chatpass_v2_scope_not_authorized"))
            return ("forbidden", "ChatGPT plan scope is not authorized. Enable Kitecue in ChatGPT settings and reconnect (403).");

        return (int)status switch
        {
            401 => ("unauthorized", "ChatGPT session expired (401). Reconnect your ChatGPT account in Settings → Models."),
            403 => ("forbidden", "ChatGPT plan access denied (403). Check plan permissions and selected model."),
            429 => ("throttled", "ChatGPT plan is rate-limited or out of usage quota (429). Wait a moment and try again."),
            400 when IsEffortRejectionBody(lower) => ("unsupported_effort", $"ChatGPT rejected the requested reasoning effort (400). {(body.Length > 180 ? body[..180] : body)}"),
            400 => ("unsupported_feature", $"ChatGPT rejected the request (400). Model may not support this tool or image input. {(body.Length > 180 ? body[..180] : body)}"),
            _ => ("http_error", $"ChatGPT request failed ({(int)status}).")
        };
    }

    internal static bool IsEffortRejectionBody(string lowerBody) =>
        lowerBody.Contains("reasoning.effort", StringComparison.Ordinal) ||
        lowerBody.Contains("reasoning_effort", StringComparison.Ordinal) ||
        (lowerBody.Contains("effort", StringComparison.Ordinal) &&
         (lowerBody.Contains("unsupported", StringComparison.Ordinal) ||
          lowerBody.Contains("invalid", StringComparison.Ordinal) ||
          lowerBody.Contains("not supported", StringComparison.Ordinal) ||
          lowerBody.Contains("reasoning", StringComparison.Ordinal)));

    internal static IReadOnlyList<string> ParseSupportedReasoningLevels(JsonElement modelElement)
    {
        var levels = new List<string>();
        foreach (var propName in new[] { "supported_reasoning_levels", "reasoning_levels", "supported_effort_levels", "reasoning_efforts" })
        {
            if (!modelElement.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in arr.EnumerateArray())
            {
                string? val = item.ValueKind == JsonValueKind.String
                    ? item.GetString()
                    : (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("effort", out var ef) && ef.ValueKind == JsonValueKind.String
                        ? ef.GetString()
                        : (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("level", out var lv) && lv.ValueKind == JsonValueKind.String
                            ? lv.GetString()
                            : null));
                if (!string.IsNullOrWhiteSpace(val) && !levels.Contains(val, StringComparer.OrdinalIgnoreCase))
                    levels.Add(val.Trim().ToLowerInvariant());
            }
        }
        return levels;
    }

    public async Task<List<PlanModel>> ModelsAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Resource + "/models");
        using var response = await SendAsync(request, ct);
        var data = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        var result = new List<PlanModel>();
        foreach (var m in data.GetProperty("models").EnumerateArray())
        {
            if (Field(m, "visibility") != "list") continue;
            string slug = Field(m, "slug");
            if (string.IsNullOrEmpty(slug)) continue;
            string display = Field(m, "display_name") is { Length: > 0 } name ? name : slug;
            var levels = ParseSupportedReasoningLevels(m);
            if (levels.Count > 0 && _capabilities is not null)
                _capabilities.SetReasoningSupport(ModelKey(slug), null, levels, _clock.UtcNow);
            result.Add(new PlanModel(slug, display, levels.Count > 0 ? levels : null));
        }
        return result;
    }

    public async Task<(bool Accepted, string Detail)> ProbeReasoningNoneAsync(string modelId, CancellationToken ct)
    {
        if (!Connected) return (false, Status);
        var dummyTool = new ProviderToolDefinition(
            "kitecue_ping",
            "No-op probe tool.",
            """{"type":"object","properties":{"ok":{"type":"boolean"}},"additionalProperties":false}""");
        var probeReq = new ProviderTurnRequest(
            ModelId: modelId,
            SystemPrompt: "Reply with OK.",
            Messages: [new ProviderMessage("user", "Say OK.")],
            Tools: [dummyTool],
            MaxTokens: 32,
            ReasoningEffort: "none");

        string? errCode = null, errMsg = null;
        bool sawDone = false;
        await foreach (var ev in StreamTurnSingleAsync(probeReq, "none", ct).ConfigureAwait(false))
        {
            if (ev.Kind == "done") sawDone = true;
            if (ev.Kind == "error") { errCode = ev.ErrorCode; errMsg = ev.ErrorMessage; }
        }

        if (sawDone && errMsg is null)
        {
            RememberEffortNoneSupport(modelId, true);
            return (true, "Accepted effort=none with function tool.");
        }

        if (errCode == "unsupported_effort")
        {
            RememberEffortNoneSupport(modelId, false);
            return (false, errMsg ?? "Rejected effort=none.");
        }

        // If 400 mentioned effort/reasoning, remember false; otherwise surface error honestly without caching false.
        if (errMsg is not null && IsEffortRejectionBody(errMsg.ToLowerInvariant()))
        {
            RememberEffortNoneSupport(modelId, false);
            return (false, errMsg);
        }

        return (false, errMsg ?? "Probe did not complete.");
    }

    public async Task<IReadOnlyList<ProviderModelInfo>> ListModelsAsync(CancellationToken cancellationToken)
    {
        var list = await ModelsAsync(cancellationToken).ConfigureAwait(false);
        return list.Select(m => new ProviderModelInfo(m.Id, m.Label, ["text"], ["text"], [], SupportedReasoningEfforts: m.SupportedReasoningEfforts)).ToList();
    }

    public async Task<CapabilityProbeResult> ProbeCapabilityAsync(string modelId, ModelRole role, CancellationToken cancellationToken)
    {
        if (!Connected)
            return new CapabilityProbeResult(role, CapabilityStatus.Unavailable, Status, 0);

        var res = await CapabilityProber.RunProbeAsync(this, modelId, role, _clock, cancellationToken).ConfigureAwait(false);
        if (_capabilities is not null)
        {
            var key = new CapabilityCacheKey(ProviderId, AccountHash, "chatgpt", modelId, "/v1/responses", "v1");
            _capabilities.SetRoleStatus(key, role, res.Status, "/v1/responses", res.EffectiveModel ?? modelId,
                res.Status == CapabilityStatus.VerifiedForRole ? null : res.Message, _clock.UtcNow);
        }
        return res;
    }

    public async Task<string> AskAsync(string model, string question, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Resource + "/responses")
        {
            Content = JsonContent.Create(new
            {
                model,
                store = false,
                stream = true,
                instructions = "Answer the question concisely.",
                input = new[] { new { role = "user", content = question } }
            })
        };
        using var response = await SendAsync(request, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await ReadReplyAsync(stream, ct);
    }

    public async IAsyncEnumerable<ProviderStreamEvent> StreamTurnAsync(
        ProviderTurnRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string? requested = request.ReasoningEffort ?? ReasoningEffort;
        string? effectiveEffort = string.IsNullOrWhiteSpace(requested)
            ? null
            : (string.Equals(requested, "auto", StringComparison.OrdinalIgnoreCase) || string.Equals(requested, "balanced", StringComparison.OrdinalIgnoreCase)
                ? ResolveEffectiveEffort(request.ModelId, requested)
                : requested.Trim().ToLowerInvariant());

        if (effectiveEffort == "none" && GetCachedEffortNoneSupport(request.ModelId) == false)
            effectiveEffort = "low";

        bool retryWithLow = false;
        await foreach (var ev in StreamTurnSingleAsync(request, effectiveEffort, cancellationToken).ConfigureAwait(false))
        {
            if (ev.Kind == "error" && ev.ErrorCode == "unsupported_effort" && effectiveEffort == "none")
            {
                RememberEffortNoneSupport(request.ModelId, false);
                retryWithLow = true;
                break;
            }
            yield return ev;
        }

        if (retryWithLow)
        {
            await foreach (var ev in StreamTurnSingleAsync(request, "low", cancellationToken).ConfigureAwait(false))
            {
                yield return ev;
            }
        }
    }

    private async IAsyncEnumerable<ProviderStreamEvent> StreamTurnSingleAsync(
        ProviderTurnRequest request,
        string? effectiveEffort,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!_usage.TryReserveRequest(out var capErr))
        {
            yield return new ProviderStreamEvent("error", ErrorCode: "session_cap", ErrorMessage: capErr);
            yield break;
        }

        string access;
        string? authErr = null;
        try
        {
            access = await GetFreshAccessTokenAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            access = string.Empty;
            authErr = ex.Message;
        }
        if (authErr is not null)
        {
            yield return new ProviderStreamEvent("error", ErrorCode: "unauthorized", ErrorMessage: authErr);
            yield break;
        }

        string payload = BuildResponsesPayload(request, effectiveEffort);
        using var httpReq = new HttpRequestMessage(HttpMethod.Post, Resource + "/responses")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        httpReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        HttpResponseMessage? resp = null;
        ProviderStreamEvent? connectErr = null;
        try
        {
            resp = await _http.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            connectErr = new ProviderStreamEvent("error", ErrorCode: "network_or_region", ErrorMessage: $"Network error contacting ChatGPT: {ex.Message}");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            connectErr = new ProviderStreamEvent("error", ErrorCode: "timeout", ErrorMessage: "ChatGPT request timed out.");
        }

        if (connectErr is not null || resp is null)
        {
            yield return connectErr ?? new ProviderStreamEvent("error", ErrorCode: "network_error", ErrorMessage: "No response from ChatGPT.");
            yield break;
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                string body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var (code, msg) = ClassifySiwcError(resp.StatusCode, body);
                yield return new ProviderStreamEvent("error", ErrorCode: code, ErrorMessage: msg, EffectiveRoute: "/v1/responses");
                yield break;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await foreach (var ev in ParseResponsesStreamAsync(stream, request.ModelId, _usage, cancellationToken).ConfigureAwait(false))
            {
                yield return ev;
            }
        }
    }

    internal static string BuildResponsesPayload(ProviderTurnRequest request, string? effort = null)
    {
        var input = new List<object>();
        foreach (var m in request.Messages)
        {
            if (m.Role == "tool" && !string.IsNullOrEmpty(m.ToolCallId))
            {
                input.Add(new { type = "function_call_output", call_id = m.ToolCallId, output = m.Text });
            }
            else if (m.Role == "assistant" && m.ToolCalls is { Count: > 0 })
            {
                if (!string.IsNullOrWhiteSpace(m.Text))
                    input.Add(new { role = "assistant", content = m.Text });
                foreach (var tc in m.ToolCalls)
                {
                    input.Add(new { type = "function_call", call_id = tc.CallId, name = tc.Name, arguments = tc.ArgumentsJson });
                }
            }
            else if (m.ImagePngBytes is { Length: > 0 })
            {
                string b64 = Convert.ToBase64String(m.ImagePngBytes);
                input.Add(new
                {
                    role = m.Role,
                    content = new object[]
                    {
                        new { type = "input_text", text = m.Text },
                        new { type = "input_image", image_url = $"data:image/png;base64,{b64}" }
                    }
                });
            }
            else
            {
                input.Add(new { role = m.Role, content = m.Text });
            }
        }

        var body = new Dictionary<string, object>
        {
            ["model"] = request.ModelId,
            ["store"] = false,
            ["stream"] = true,
            ["instructions"] = string.IsNullOrWhiteSpace(request.SystemPrompt) ? PlannerPrompts.SystemInstruction : request.SystemPrompt,
            ["input"] = input
        };

        string? eff = (effort ?? request.ReasoningEffort)?.Trim().ToLowerInvariant();
        if (eff is "none" or "low" or "medium" or "high")
            body["reasoning"] = new { effort = eff };

        if (request.Tools is { Count: > 0 })
        {
            body["tools"] = request.Tools.Select(t => new
            {
                type = "function",
                name = t.Name,
                description = t.Description,
                parameters = JsonSerializer.Deserialize<JsonElement>(t.ParametersJsonSchema)
            }).ToArray();
        }

        return JsonSerializer.Serialize(body);
    }

    internal static async IAsyncEnumerable<ProviderStreamEvent> ParseResponsesStreamAsync(
        Stream stream,
        string requestedModel,
        SessionUsageTracker usage,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var toolAccum = new Dictionary<string, (string CallId, string Name, StringBuilder Args)>(StringComparer.Ordinal);
        var seenCallIds = new HashSet<string>(StringComparer.Ordinal);
        string? effectiveModel = requestedModel;
        bool completed = false;

        await foreach (var part in SseParser.ReadEventsAsync(stream, ct).ConfigureAwait(false))
        {
            if (part.Data == "[DONE]") break;
            JsonDocument? doc = null;
            string? parseErr = null;
            try { doc = JsonDocument.Parse(part.Data); }
            catch (JsonException ex) { parseErr = ex.Message; }
            if (parseErr is not null || doc is null)
            {
                yield return new ProviderStreamEvent("error", ErrorCode: "malformed_json", ErrorMessage: $"Malformed SSE JSON: {parseErr}");
                continue;
            }

            using (doc)
            {
                var obj = doc.RootElement;
                string type = Field(obj, "type");
                if (obj.TryGetProperty("response", out var rMeta) && rMeta.ValueKind == JsonValueKind.Object &&
                    rMeta.TryGetProperty("model", out var mEl) && mEl.ValueKind == JsonValueKind.String)
                {
                    effectiveModel = mEl.GetString();
                }

                switch (type)
                {
                    case "response.output_text.delta":
                    {
                        string delta = Field(obj, "delta");
                        if (!string.IsNullOrEmpty(delta))
                            yield return new ProviderStreamEvent("text", TextDelta: delta, EffectiveModel: effectiveModel, EffectiveRoute: "/v1/responses");
                        break;
                    }
                    case "response.output_item.added":
                    {
                        if (obj.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object &&
                            Field(item, "type") == "function_call")
                        {
                            string itemId = Field(item, "id");
                            string callId = Field(item, "call_id");
                            if (string.IsNullOrEmpty(callId)) callId = itemId;
                            string name = Field(item, "name");
                            if (!string.IsNullOrEmpty(itemId))
                                toolAccum[itemId] = (callId, name, new StringBuilder());
                        }
                        break;
                    }
                    case "response.function_call_arguments.delta":
                    {
                        string itemId = Field(obj, "item_id");
                        string delta = Field(obj, "delta");
                        if (toolAccum.TryGetValue(itemId, out var acc))
                            acc.Args.Append(delta);
                        break;
                    }
                    case "response.function_call_arguments.done":
                    {
                        string itemId = Field(obj, "item_id");
                        string finalArgs = Field(obj, "arguments");
                        if (toolAccum.TryGetValue(itemId, out var acc))
                        {
                            toolAccum.Remove(itemId);
                            string args = string.IsNullOrWhiteSpace(finalArgs) ? acc.Args.ToString() : finalArgs;
                            if (string.IsNullOrWhiteSpace(args)) args = "{}";
                            if (seenCallIds.Add(acc.CallId))
                                yield return ValidateToolCall(acc.CallId, acc.Name, args, effectiveModel);
                        }
                        break;
                    }
                    case "response.output_item.done":
                    {
                        if (obj.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object &&
                            Field(item, "type") == "function_call")
                        {
                            string itemId = Field(item, "id");
                            string callId = Field(item, "call_id");
                            if (string.IsNullOrEmpty(callId)) callId = itemId;
                            string name = Field(item, "name");
                            string args = Field(item, "arguments");
                            toolAccum.Remove(itemId);
                            if (!string.IsNullOrEmpty(name) && seenCallIds.Add(callId))
                                yield return ValidateToolCall(callId, name, string.IsNullOrWhiteSpace(args) ? "{}" : args, effectiveModel);
                        }
                        break;
                    }
                    case "response.completed":
                    {
                        completed = true;
                        if (obj.TryGetProperty("response", out var respObj) && respObj.ValueKind == JsonValueKind.Object &&
                            respObj.TryGetProperty("usage", out var uObj) && uObj.ValueKind == JsonValueKind.Object)
                        {
                            int pt = uObj.TryGetProperty("input_tokens", out var pte) && pte.TryGetInt32(out int ptv) ? ptv : 0;
                            int ctok = uObj.TryGetProperty("output_tokens", out var cte) && cte.TryGetInt32(out int ctv) ? ctv : 0;
                            int cached = uObj.TryGetProperty("input_tokens_details", out var itd) && itd.ValueKind == JsonValueKind.Object &&
                                         itd.TryGetProperty("cached_tokens", out var cche) && cche.TryGetInt32(out int cchv) ? cchv : 0;
                            usage.RecordUsage(pt, ctok, null);
                            yield return new ProviderStreamEvent("usage", PromptTokens: pt, CompletionTokens: ctok, EffectiveModel: effectiveModel, EffectiveRoute: "/v1/responses", CachedTokens: cached);
                        }
                        yield return new ProviderStreamEvent("done", EffectiveModel: effectiveModel, EffectiveRoute: "/v1/responses");
                        yield break;
                    }
                    case "error":
                    case "response.failed":
                    case "response.incomplete":
                    {
                        string errMsg = obj.TryGetProperty("error", out var ee) && ee.ValueKind == JsonValueKind.Object && ee.TryGetProperty("message", out var me)
                            ? me.GetString() ?? "ChatGPT did not complete the response."
                            : Field(obj, "message") is { Length: > 0 } m ? m : "ChatGPT did not complete the response. Check your plan and model selection.";
                        yield return new ProviderStreamEvent("error", ErrorCode: "provider_error", ErrorMessage: errMsg, EffectiveModel: effectiveModel, EffectiveRoute: "/v1/responses");
                        yield break;
                    }
                }
            }
        }

        // Never execute partially received tool calls if response.completed never arrived!
        if (!completed)
        {
            yield return new ProviderStreamEvent("error", ErrorCode: "incomplete_stream",
                ErrorMessage: "ChatGPT stream ended before response.completed; partial output discarded.",
                EffectiveModel: effectiveModel, EffectiveRoute: "/v1/responses");
        }
    }

    private static ProviderStreamEvent ValidateToolCall(string callId, string name, string rawArgs, string? model)
    {
        try
        {
            using var _ = JsonDocument.Parse(rawArgs);
            return new ProviderStreamEvent("tool_call", ToolCallId: callId, ToolName: name, ToolArgumentsJson: rawArgs,
                EffectiveModel: model, EffectiveRoute: "/v1/responses");
        }
        catch (JsonException ex)
        {
            return new ProviderStreamEvent("error", ErrorCode: "invalid_tool_arguments",
                ErrorMessage: $"Tool call '{name}' had invalid JSON arguments: {ex.Message}",
                ToolCallId: callId, ToolName: name, EffectiveModel: model, EffectiveRoute: "/v1/responses");
        }
    }

    internal static async Task<string> ReadReplyAsync(Stream stream, CancellationToken ct)
    {
        var answer = new StringBuilder();
        await foreach (var part in SseParser.ReadEventsAsync(stream, ct))
        {
            if (part.Data == "[DONE]") break;
            using var doc = JsonDocument.Parse(part.Data);
            var obj = doc.RootElement;
            switch (Field(obj, "type"))
            {
                case "response.output_text.delta": answer.Append(Field(obj, "delta")); break;
                case "response.completed" when answer.Length > 0: return answer.ToString().Trim();
                case "error":
                case "response.failed":
                case "response.incomplete":
                    throw new InvalidOperationException("ChatGPT didn’t finish. Check your plan and model selection.");
            }
        }
        throw new InvalidOperationException("ChatGPT returned no completed answer. Try again.");
    }
}
