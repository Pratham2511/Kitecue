using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Kitecue.Core;

namespace Kitecue.Providers;

public sealed record SessionUsageSnapshot(
    int RequestCount,
    int PromptTokens,
    int CompletionTokens,
    decimal EstimatedCostUsd,
    int MaxRequestsCap,
    decimal MaxCostUsdCap);

public sealed class SessionUsageTracker
{
    private readonly object _gate = new();
    private int _requests;
    private int _promptTokens;
    private int _completionTokens;
    private decimal _estimatedCost;

    public int MaxRequestsCap { get; set; } = 100;
    public decimal MaxCostUsdCap { get; set; } = 2.00m;

    public bool TryReserveRequest(out string? error)
    {
        lock (_gate)
        {
            if (_requests >= MaxRequestsCap)
            {
                error = $"Per-session request cap ({MaxRequestsCap}) reached.";
                return false;
            }
            if (_estimatedCost >= MaxCostUsdCap)
            {
                error = $"Per-session cost cap (${MaxCostUsdCap:0.00}) reached.";
                return false;
            }
            _requests++;
            error = null;
            return true;
        }
    }

    public void RecordUsage(int promptTokens, int completionTokens, decimal? estimatedCostUsd)
    {
        lock (_gate)
        {
            _promptTokens += Math.Max(0, promptTokens);
            _completionTokens += Math.Max(0, completionTokens);
            if (estimatedCostUsd.HasValue && estimatedCostUsd.Value > 0)
                _estimatedCost += estimatedCostUsd.Value;
        }
    }

    public SessionUsageSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            return new SessionUsageSnapshot(
                _requests, _promptTokens, _completionTokens, _estimatedCost, MaxRequestsCap, MaxCostUsdCap);
        }
    }
}

public sealed record HttpErrorClassification(
    string ErrorCode,
    string Message,
    bool IsRetryableSafeRead,
    TimeSpan? RetryAfter = null);

/// <summary>
/// Shared OpenAI-compatible HTTP + SSE streaming client enforcing:
/// - pinned allowed host (never forwards Authorization on cross-host redirect; AllowAutoRedirect = false)
/// - incremental UTF-8 safe SSE parsing
/// - fragmented tool-call accumulation emitted only at finish_reason / stream end
/// - cross-reconnect tool-call ID deduplication
/// - Retry-After handling for safe reads only (never auto-retries action turns)
/// - support for both /chat/completions and /responses event dialects
/// </summary>
public sealed class OpenAiCompatClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _allowedHost;
    private readonly bool _ownsHttp;
    private readonly IClock _clock;
    private readonly SessionUsageTracker _usage;
    private readonly HashSet<string> _seenToolCallIds = new(StringComparer.Ordinal);
    private readonly object _dedupLock = new();

    public OpenAiCompatClient(
        string allowedHost,
        IClock clock,
        SessionUsageTracker? usage = null,
        HttpMessageHandler? customHandler = null,
        TimeSpan? timeout = null)
    {
        _allowedHost = allowedHost;
        _clock = clock;
        _usage = usage ?? new SessionUsageTracker();

        if (customHandler is not null)
        {
            _http = new HttpClient(customHandler, disposeHandler: false);
            _ownsHttp = true;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            _http = new HttpClient(handler, disposeHandler: true);
            _ownsHttp = true;
        }
        _http.Timeout = timeout ?? TimeSpan.FromSeconds(60);
    }

    public SessionUsageTracker Usage => _usage;

    public void EnsureHostAllowed(Uri uri)
    {
        if (!string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Refused non-HTTPS provider URL: {uri.Scheme}.");
        if (!string.Equals(uri.Host, _allowedHost, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Blocked request to disallowed host '{uri.Host}' (expected '{_allowedHost}').");
    }

    public bool TryMarkToolCallSeen(string callId)
    {
        if (string.IsNullOrWhiteSpace(callId)) return true;
        lock (_dedupLock)
        {
            return _seenToolCallIds.Add(callId);
        }
    }

    public void ClearToolCallDeduplication()
    {
        lock (_dedupLock) _seenToolCallIds.Clear();
    }

    public async Task<(bool Ok, string Body, HttpStatusCode Status, HttpResponseHeaders? Headers, HttpErrorClassification? Error)> GetJsonAsync(
        Uri uri,
        string? bearerToken,
        int maxSafeReadRetries,
        CancellationToken cancellationToken)
    {
        EnsureHostAllowed(uri);
        int attempt = 0;

        while (true)
        {
            if (!_usage.TryReserveRequest(out var capErr))
            {
                return (false, string.Empty, HttpStatusCode.TooManyRequests, null,
                    new HttpErrorClassification("session_cap", capErr!, IsRetryableSafeRead: false));
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            if (!string.IsNullOrEmpty(bearerToken))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            HttpResponseMessage resp;
            try
            {
                resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex)
            {
                return (false, string.Empty, HttpStatusCode.ServiceUnavailable, null,
                    new HttpErrorClassification("network_or_region", $"Network/DNS error contacting {_allowedHost}: {ex.Message}", IsRetryableSafeRead: false));
            }

            using (resp)
            {
                if (IsRedirect(resp.StatusCode))
                {
                    var loc = resp.Headers.Location;
                    return (false, string.Empty, resp.StatusCode, resp.Headers,
                        new HttpErrorClassification("redirect_blocked",
                            $"Blocked redirect ({(int)resp.StatusCode}) to '{loc}' so credentials are never forwarded.",
                            IsRetryableSafeRead: false));
                }

                string body = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                    return (true, body, resp.StatusCode, resp.Headers, null);

                var cls = ClassifyHttpError(resp.StatusCode, resp.Headers, body);
                if (cls.IsRetryableSafeRead && attempt < maxSafeReadRetries)
                {
                    attempt++;
                    var delay = cls.RetryAfter ?? TimeSpan.FromMilliseconds(250 * attempt + Random.Shared.Next(50, 200));
                    if (delay > TimeSpan.FromSeconds(5)) delay = TimeSpan.FromSeconds(5);
                    await _clock.DelayAsync(delay, cancellationToken).ConfigureAwait(false);
                    continue;
                }
                return (false, body, resp.StatusCode, resp.Headers, cls);
            }
        }
    }

    public async IAsyncEnumerable<ProviderStreamEvent> StreamPostSseAsync(
        Uri uri,
        string? bearerToken,
        string jsonPayload,
        string endpointPath,
        bool isResponsesDialect,
        IReadOnlyDictionary<string, string>? extraHeaders,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        EnsureHostAllowed(uri);

        if (!_usage.TryReserveRequest(out var capErr))
        {
            yield return new ProviderStreamEvent("error", ErrorCode: "session_cap", ErrorMessage: capErr);
            yield break;
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrEmpty(bearerToken))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (extraHeaders is not null)
        {
            foreach (var kv in extraHeaders) req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
        }

        HttpResponseMessage? resp = null;
        ProviderStreamEvent? connectErr = null;
        try
        {
            resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            connectErr = new ProviderStreamEvent("error", ErrorCode: "network_or_region",
                ErrorMessage: $"Network/DNS error contacting {_allowedHost}: {ex.Message}");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            connectErr = new ProviderStreamEvent("error", ErrorCode: "timeout",
                ErrorMessage: "Request timed out. Kitecue will NOT replay an action after a timeout.");
        }

        if (connectErr is not null || resp is null)
        {
            yield return connectErr ?? new ProviderStreamEvent("error", ErrorCode: "network_error", ErrorMessage: "No HTTP response.");
            yield break;
        }

        using (resp)
        {
            if (IsRedirect(resp.StatusCode))
            {
                var loc = resp.Headers.Location;
                yield return new ProviderStreamEvent("error", ErrorCode: "redirect_blocked",
                    ErrorMessage: $"Rejected redirect ({(int)resp.StatusCode}) to '{loc}' to protect credentials.");
                yield break;
            }

            if (!resp.IsSuccessStatusCode)
            {
                string errBody = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var cls = ClassifyHttpError(resp.StatusCode, resp.Headers, errBody);
                yield return new ProviderStreamEvent("error", ErrorCode: cls.ErrorCode, ErrorMessage: cls.Message, EffectiveRoute: endpointPath);
                yield break;
            }

            string? effectiveProvider = resp.Headers.TryGetValues("x-openrouter-provider", out var pv)
                ? pv.FirstOrDefault()
                : null;
            string? effectiveModel = null;

            // Tool call fragments indexed by call index (Chat Completions) or item_id (Responses)
            var toolAccum = new Dictionary<int, (string Id, string Name, StringBuilder Args)>();
            var respToolAccum = new Dictionary<string, (string CallId, string Name, StringBuilder Args)>(StringComparer.Ordinal);
            bool doneEmitted = false;

            await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await foreach (var sse in SseParser.ReadEventsAsync(stream, cancellationToken).ConfigureAwait(false))
            {
                if (sse.Data == "[DONE]")
                {
                    foreach (var ev in FlushAccumulatedTools(toolAccum, respToolAccum, effectiveModel, effectiveProvider ?? endpointPath))
                        yield return ev;
                    if (!doneEmitted)
                    {
                        doneEmitted = true;
                        yield return new ProviderStreamEvent("done", EffectiveModel: effectiveModel, EffectiveRoute: effectiveProvider ?? endpointPath);
                    }
                    yield break;
                }

                JsonDocument? doc = null;
                string? parseError = null;
                try
                {
                    doc = JsonDocument.Parse(sse.Data);
                }
                catch (JsonException ex)
                {
                    parseError = ex.Message;
                }
                if (parseError is not null || doc is null)
                {
                    yield return new ProviderStreamEvent("error", ErrorCode: "malformed_json",
                        ErrorMessage: $"Malformed SSE JSON chunk: {parseError}");
                    continue;
                }

                using (doc)
                {
                    var root = doc.RootElement;
                    if (isResponsesDialect)
                    {
                        foreach (var ev in ParseResponsesEvent(root, sse.Event, respToolAccum, ref effectiveModel, endpointPath))
                        {
                            if (ev.Kind == "done") doneEmitted = true;
                            yield return ev;
                        }
                    }
                    else
                    {
                        if (root.TryGetProperty("model", out var mEl) && mEl.ValueKind == JsonValueKind.String)
                            effectiveModel = mEl.GetString();
                        if (root.TryGetProperty("provider", out var pEl) && pEl.ValueKind == JsonValueKind.String)
                            effectiveProvider = pEl.GetString();

                        if (root.TryGetProperty("error", out var errEl))
                        {
                            string eMsg = errEl.ValueKind == JsonValueKind.Object && errEl.TryGetProperty("message", out var em)
                                ? em.GetString() ?? errEl.GetRawText()
                                : errEl.GetRawText();
                            yield return new ProviderStreamEvent("error", ErrorCode: "provider_error", ErrorMessage: eMsg,
                                EffectiveModel: effectiveModel, EffectiveRoute: effectiveProvider ?? endpointPath);
                            continue;
                        }

                        if (root.TryGetProperty("usage", out var usageEl) && usageEl.ValueKind == JsonValueKind.Object)
                        {
                            int pt = usageEl.TryGetProperty("prompt_tokens", out var pte) && pte.TryGetInt32(out int ptv) ? ptv : 0;
                            int ct = usageEl.TryGetProperty("completion_tokens", out var cte) && cte.TryGetInt32(out int ctv) ? ctv : 0;
                            int cached = 0;
                            if (usageEl.TryGetProperty("prompt_tokens_details", out var ptd) && ptd.ValueKind == JsonValueKind.Object &&
                                ptd.TryGetProperty("cached_tokens", out var cche1) && cche1.TryGetInt32(out int cchv1))
                            {
                                cached = cchv1;
                            }
                            else if (usageEl.TryGetProperty("input_tokens_details", out var itd) && itd.ValueKind == JsonValueKind.Object &&
                                     itd.TryGetProperty("cached_tokens", out var cche2) && cche2.TryGetInt32(out int cchv2))
                            {
                                cached = cchv2;
                            }
                            decimal? cost = usageEl.TryGetProperty("cost", out var ce) && ce.TryGetDecimal(out decimal cv) ? cv : null;
                            _usage.RecordUsage(pt, ct, cost);
                            yield return new ProviderStreamEvent("usage", PromptTokens: pt, CompletionTokens: ct, EstimatedCostUsd: cost,
                                EffectiveModel: effectiveModel, EffectiveRoute: effectiveProvider ?? endpointPath, CachedTokens: cached);
                        }

                        if (root.TryGetProperty("choices", out var choicesEl) && choicesEl.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var choice in choicesEl.EnumerateArray())
                            {
                                if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
                                {
                                    if (delta.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String)
                                    {
                                        string? txt = contentEl.GetString();
                                        if (!string.IsNullOrEmpty(txt))
                                        {
                                            yield return new ProviderStreamEvent("text", TextDelta: txt,
                                                EffectiveModel: effectiveModel, EffectiveRoute: effectiveProvider ?? endpointPath);
                                        }
                                    }

                                    if (delta.TryGetProperty("tool_calls", out var tcsEl) && tcsEl.ValueKind == JsonValueKind.Array)
                                    {
                                        foreach (var tc in tcsEl.EnumerateArray())
                                        {
                                            int idx = tc.TryGetProperty("index", out var ie) && ie.TryGetInt32(out int iv) ? iv : 0;
                                            if (!toolAccum.TryGetValue(idx, out var acc))
                                            {
                                                acc = (string.Empty, string.Empty, new StringBuilder());
                                            }
                                            if (tc.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                                                acc.Id = idEl.GetString() ?? acc.Id;
                                            if (tc.TryGetProperty("function", out var fnEl) && fnEl.ValueKind == JsonValueKind.Object)
                                            {
                                                if (fnEl.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String)
                                                    acc.Name = nEl.GetString() ?? acc.Name;
                                                if (fnEl.TryGetProperty("arguments", out var aEl) && aEl.ValueKind == JsonValueKind.String)
                                                    acc.Args.Append(aEl.GetString());
                                            }
                                            toolAccum[idx] = acc;
                                        }
                                    }
                                }

                                if (choice.TryGetProperty("finish_reason", out var frEl) && frEl.ValueKind == JsonValueKind.String)
                                {
                                    string? fr = frEl.GetString();
                                    if (fr is "tool_calls" or "stop" or "function_call")
                                    {
                                        foreach (var ev in FlushAccumulatedTools(toolAccum, respToolAccum, effectiveModel, effectiveProvider ?? endpointPath))
                                            yield return ev;
                                    }
                                }
                            }
                        }
                    }
                }
            }

            foreach (var ev in FlushAccumulatedTools(toolAccum, respToolAccum, effectiveModel, effectiveProvider ?? endpointPath))
                yield return ev;

            if (!doneEmitted)
            {
                yield return new ProviderStreamEvent("done", EffectiveModel: effectiveModel, EffectiveRoute: effectiveProvider ?? endpointPath);
            }
        }
    }

    private IEnumerable<ProviderStreamEvent> FlushAccumulatedTools(
        Dictionary<int, (string Id, string Name, StringBuilder Args)> chatTools,
        Dictionary<string, (string CallId, string Name, StringBuilder Args)> respTools,
        string? effectiveModel,
        string? effectiveRoute)
    {
        var emitted = new List<ProviderStreamEvent>();
        foreach (var (_, acc) in chatTools.OrderBy(k => k.Key))
        {
            string callId = string.IsNullOrEmpty(acc.Id) ? $"call_{Guid.NewGuid():N}" : acc.Id;
            if (!TryMarkToolCallSeen(callId)) continue;
            emitted.Add(ValidateAndBuildToolEvent(callId, acc.Name, acc.Args.ToString(), effectiveModel, effectiveRoute));
        }
        chatTools.Clear();

        foreach (var (_, acc) in respTools)
        {
            string callId = string.IsNullOrEmpty(acc.CallId) ? $"call_{Guid.NewGuid():N}" : acc.CallId;
            if (!TryMarkToolCallSeen(callId)) continue;
            emitted.Add(ValidateAndBuildToolEvent(callId, acc.Name, acc.Args.ToString(), effectiveModel, effectiveRoute));
        }
        respTools.Clear();
        return emitted;
    }

    private static ProviderStreamEvent ValidateAndBuildToolEvent(
        string callId, string name, string rawArgs, string? model, string? route)
    {
        string args = string.IsNullOrWhiteSpace(rawArgs) ? "{}" : rawArgs;
        try
        {
            using var _ = JsonDocument.Parse(args);
            return new ProviderStreamEvent("tool_call",
                ToolCallId: callId, ToolName: name, ToolArgumentsJson: args,
                EffectiveModel: model, EffectiveRoute: route);
        }
        catch (JsonException ex)
        {
            return new ProviderStreamEvent("error",
                ErrorCode: "invalid_tool_arguments",
                ErrorMessage: $"Tool call '{name}' produced invalid JSON arguments: {ex.Message}",
                ToolCallId: callId, ToolName: name, EffectiveModel: model, EffectiveRoute: route);
        }
    }

    private IEnumerable<ProviderStreamEvent> ParseResponsesEvent(
        JsonElement root,
        string? eventName,
        Dictionary<string, (string CallId, string Name, StringBuilder Args)> toolAccum,
        ref string? effectiveModel,
        string endpointPath)
    {
        var list = new List<ProviderStreamEvent>();
        string type = root.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String
            ? tEl.GetString() ?? eventName ?? ""
            : eventName ?? "";

        if (root.TryGetProperty("response", out var respObj) && respObj.ValueKind == JsonValueKind.Object)
        {
            if (respObj.TryGetProperty("model", out var mEl) && mEl.ValueKind == JsonValueKind.String)
                effectiveModel = mEl.GetString();
        }

        if (type == "response.output_text.delta" &&
            root.TryGetProperty("delta", out var dEl) && dEl.ValueKind == JsonValueKind.String)
        {
            list.Add(new ProviderStreamEvent("text", TextDelta: dEl.GetString(),
                EffectiveModel: effectiveModel, EffectiveRoute: endpointPath));
        }
        else if (type == "response.output_item.added" &&
                 root.TryGetProperty("item", out var itemEl) && itemEl.ValueKind == JsonValueKind.Object &&
                 itemEl.TryGetProperty("type", out var itEl) && itEl.GetString() == "function_call")
        {
            string itemId = itemEl.TryGetProperty("id", out var ie) ? ie.GetString() ?? "" : "";
            string callId = itemEl.TryGetProperty("call_id", out var ce) ? ce.GetString() ?? itemId : itemId;
            string name = itemEl.TryGetProperty("name", out var ne) ? ne.GetString() ?? "" : "";
            if (!string.IsNullOrEmpty(itemId))
                toolAccum[itemId] = (callId, name, new StringBuilder());
        }
        else if (type == "response.function_call_arguments.delta")
        {
            string itemId = root.TryGetProperty("item_id", out var ie) ? ie.GetString() ?? "" : "";
            string delta = root.TryGetProperty("delta", out var de) ? de.GetString() ?? "" : "";
            if (toolAccum.TryGetValue(itemId, out var acc))
                acc.Args.Append(delta);
        }
        else if (type == "response.function_call_arguments.done")
        {
            string itemId = root.TryGetProperty("item_id", out var ie) ? ie.GetString() ?? "" : "";
            string finalArgs = root.TryGetProperty("arguments", out var ae) ? ae.GetString() ?? "{}" : "{}";
            if (toolAccum.TryGetValue(itemId, out var acc))
            {
                toolAccum.Remove(itemId);
                if (TryMarkToolCallSeen(acc.CallId))
                    list.Add(ValidateAndBuildToolEvent(acc.CallId, acc.Name, finalArgs, effectiveModel, endpointPath));
            }
        }
        else if (type == "response.completed")
        {
            if (root.TryGetProperty("response", out var rEl) && rEl.TryGetProperty("usage", out var uEl))
            {
                int pt = uEl.TryGetProperty("input_tokens", out var pte) && pte.TryGetInt32(out int ptv) ? ptv : 0;
                int ct = uEl.TryGetProperty("output_tokens", out var cte) && cte.TryGetInt32(out int ctv) ? ctv : 0;
                int cached = uEl.TryGetProperty("input_tokens_details", out var itd) && itd.ValueKind == JsonValueKind.Object &&
                             itd.TryGetProperty("cached_tokens", out var cche) && cche.TryGetInt32(out int cchv) ? cchv : 0;
                _usage.RecordUsage(pt, ct, null);
                list.Add(new ProviderStreamEvent("usage", PromptTokens: pt, CompletionTokens: ct,
                    EffectiveModel: effectiveModel, EffectiveRoute: endpointPath, CachedTokens: cached));
            }
            list.Add(new ProviderStreamEvent("done", EffectiveModel: effectiveModel, EffectiveRoute: endpointPath));
        }
        else if (type == "error")
        {
            string msg = root.TryGetProperty("message", out var me) ? me.GetString() ?? root.GetRawText() : root.GetRawText();
            list.Add(new ProviderStreamEvent("error", ErrorCode: "provider_error", ErrorMessage: msg,
                EffectiveModel: effectiveModel, EffectiveRoute: endpointPath));
        }

        return list;
    }

    public static HttpErrorClassification ClassifyHttpError(HttpStatusCode status, HttpResponseHeaders? headers, string body)
    {
        string snippet = body.Length > 240 ? body[..240] : body;
        return (int)status switch
        {
            401 => new("unauthorized", $"Authentication failed (401). Check or replace your API key in Settings → Models. {snippet}", false),
            403 => new("forbidden", $"Access denied (403). Your key may lack model/region entitlement. {snippet}", false),
            404 => new("wrong_route_or_model", $"Endpoint or model not found (404). Verify route path and model ID. {snippet}", false),
            429 => new("throttled", $"Rate limited (429). Retry shortly. {snippet}", true, ParseRetryAfter(headers)),
            400 => new("unsupported_feature", $"Bad request (400). Model may not support requested parameter (tools/image). {snippet}", false),
            >= 500 => new("unavailable", $"Provider error ({(int)status}). {snippet}", true, ParseRetryAfter(headers)),
            _ => new("http_error", $"HTTP {(int)status}: {snippet}", false)
        };
    }

    private static TimeSpan? ParseRetryAfter(HttpResponseHeaders? headers)
    {
        if (headers?.RetryAfter is null) return null;
        if (headers.RetryAfter.Delta.HasValue) return headers.RetryAfter.Delta.Value;
        if (headers.RetryAfter.Date.HasValue)
        {
            var d = headers.RetryAfter.Date.Value - DateTimeOffset.UtcNow;
            return d > TimeSpan.Zero ? d : TimeSpan.Zero;
        }
        return null;
    }

    private static bool IsRedirect(HttpStatusCode code)
        => (int)code is 301 or 302 or 303 or 307 or 308;

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }
}
