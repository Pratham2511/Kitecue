using System.Net;
using System.Text.Json;
using Kitecue.Core;

namespace Kitecue.Providers;

/// <summary>
/// Required Amazon Bedrock Mantle provider adapter (https://bedrock-mantle.{region}.api.aws).
/// Enforces:
/// - validated AWS Mantle region allowlist (verified against AWS docs 2026-12-21)
/// - rejects IAM access key IDs (AKIA.../ASIA...) with clear explanation
/// - fixed inference route allowlist (/v1/chat/completions, /openai/v1/chat/completions, /v1/responses, /openai/v1/responses)
/// - never calls bedrock-runtime
/// - isolates credentials completely from OpenRouter
/// </summary>
public sealed class BedrockMantleProvider : IModelProvider, IDisposable
{
    /// <summary>
    /// Supported AWS Bedrock Mantle commercial regions verified against AWS documentation on 2026-12-21.
    /// Note: us-west-1 supports bedrock-runtime only and is intentionally excluded.
    /// </summary>
    public static readonly IReadOnlyList<string> SupportedRegions =
    [
        "us-east-1",
        "us-east-2",
        "us-west-2",
        "eu-central-1",
        "eu-north-1",
        "eu-south-1",
        "eu-west-1",
        "eu-west-2",
        "ap-northeast-1"
    ];

    public static readonly IReadOnlyList<string> AllowedInferenceRoutes =
    [
        "/v1/chat/completions",
        "/openai/v1/chat/completions",
        "/v1/responses",
        "/openai/v1/responses"
    ];

    private readonly ICredentialStore _credentials;
    private readonly CapabilityStore _capabilities;
    private readonly IClock _clock;
    private readonly string _region;
    private readonly OpenAiCompatClient _client;

    public BedrockMantleProvider(
        string region,
        ICredentialStore credentials,
        CapabilityStore capabilities,
        IClock clock,
        SessionUsageTracker? usage = null,
        HttpMessageHandler? customHandler = null)
    {
        if (string.IsNullOrWhiteSpace(region) || !SupportedRegions.Contains(region, StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Region '{region}' is not in the supported Bedrock Mantle region list ({string.Join(", ", SupportedRegions)}).",
                nameof(region));
        }

        _region = region.ToLowerInvariant();
        _credentials = credentials;
        _capabilities = capabilities;
        _clock = clock;
        AllowedHost = $"bedrock-mantle.{_region}.api.aws";
        BaseUrl = $"https://{AllowedHost}";
        _client = new OpenAiCompatClient(AllowedHost, clock, usage, customHandler);
    }

    public string ProviderId => ProviderRegistry.BedrockMantleId;
    public string DisplayName => $"Amazon Bedrock Mantle ({_region})";
    public string Region => _region;
    public string AllowedHost { get; }
    public string BaseUrl { get; }
    public OpenAiCompatClient Client => _client;

    public static (bool Valid, string? Error) ValidateBedrockBearerKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return (false, "Bedrock API key is missing. Enter it in Settings → Models.");
        string trimmed = key.Trim();
        if (trimmed.StartsWith("AKIA", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("ASIA", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "Ordinary AWS IAM access key IDs (AKIA/ASIA...) are not valid Bedrock Mantle Bearer keys. Generate an Amazon Bedrock API key in AWS Console.");
        }
        return (true, null);
    }

    public static bool IsAllowedRoute(string route)
        => AllowedInferenceRoutes.Contains(route, StringComparer.Ordinal);

    private string? GetApiKey() => _credentials.ReadSecret($"bedrock_mantle_api_key");

    public async Task<IReadOnlyList<ProviderModelInfo>> ListModelsAsync(CancellationToken cancellationToken)
    {
        string? key = GetApiKey();
        var (valid, keyErr) = ValidateBedrockBearerKey(key);
        if (!valid) throw new InvalidOperationException(keyErr);

        var uri = new Uri($"{BaseUrl}/v1/models");
        var (ok, body, status, _, err) = await _client.GetJsonAsync(uri, key, maxSafeReadRetries: 2, cancellationToken).ConfigureAwait(false);
        if (!ok)
        {
            string classified = ClassifyMantleError(status, err?.ErrorCode, err?.Message ?? body);
            throw new InvalidOperationException(classified);
        }

        using var doc = JsonDocument.Parse(body);
        var list = new List<ProviderModelInfo>();
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var m in data.EnumerateArray())
        {
            string id = m.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
            if (string.IsNullOrEmpty(id)) continue;
            string owner = m.TryGetProperty("owned_by", out var oEl) ? oEl.GetString() ?? "aws" : "aws";
            // Capabilities remain Unknown/Listed until probed — never assume from name!
            list.Add(new ProviderModelInfo(id, $"{id} ({owner})", ["text"], ["text"], []));
        }
        return list;
    }

    public async Task<CapabilityProbeResult> ProbeCapabilityAsync(string modelId, ModelRole role, CancellationToken cancellationToken)
    {
        string? key = GetApiKey();
        var (valid, keyErr) = ValidateBedrockBearerKey(key);
        if (!valid)
            return new CapabilityProbeResult(role, CapabilityStatus.Unavailable, keyErr!, 0);

        string accountHash = CapabilityStore.ComputeAccountHash(key, _region);
        var cachedRoute = _capabilities.FindVerifiedRoute(ProviderId, accountHash, _region, modelId);
        var routesToTry = cachedRoute is not null && IsAllowedRoute(cachedRoute)
            ? new[] { cachedRoute }.Concat(AllowedInferenceRoutes.Where(r => r != cachedRoute)).ToArray()
            : AllowedInferenceRoutes.ToArray();

        CapabilityProbeResult? lastResult = null;
        foreach (var route in routesToTry)
        {
            var res = await CapabilityProber.RunProbeAsync(this, modelId, role, _clock, cancellationToken, routeOverride: route)
                .ConfigureAwait(false);
            lastResult = res;

            var cacheKey = new CapabilityCacheKey(ProviderId, accountHash, _region, modelId, route, "v1");
            if (res.Status == CapabilityStatus.VerifiedForRole)
            {
                _capabilities.SetRoleStatus(cacheKey, role, res.Status, effectiveRoute: route, effectiveModel: res.EffectiveModel,
                    error: null, checkedAtUtc: _clock.UtcNow);
                return res with { EffectiveRoute = route };
            }

            // Only keep trying alternate routes if this route returned 404 wrong_route
            if (!res.Message.Contains("wrong_route", StringComparison.OrdinalIgnoreCase) &&
                !res.Message.Contains("404", StringComparison.OrdinalIgnoreCase))
            {
                _capabilities.SetRoleStatus(cacheKey, role, res.Status, effectiveRoute: route, error: res.Message, checkedAtUtc: _clock.UtcNow);
                return res with { EffectiveRoute = route };
            }
        }

        return lastResult ?? new CapabilityProbeResult(role, CapabilityStatus.Unavailable,
            "No allowed Bedrock Mantle inference route succeeded.", 0);
    }

    public IAsyncEnumerable<ProviderStreamEvent> StreamTurnAsync(ProviderTurnRequest request, CancellationToken cancellationToken)
    {
        string? key = GetApiKey();
        var (valid, keyErr) = ValidateBedrockBearerKey(key);
        if (!valid)
            return SingleErrorAsync("invalid_key_format", keyErr!);

        string route = request.RouteOverride ?? "";
        if (string.IsNullOrEmpty(route))
        {
            string accountHash = CapabilityStore.ComputeAccountHash(key, _region);
            route = _capabilities.FindVerifiedRoute(ProviderId, accountHash, _region, request.ModelId)
                    ?? AllowedInferenceRoutes[0];
        }

        if (!IsAllowedRoute(route))
        {
            return SingleErrorAsync("disallowed_route",
                $"Route '{route}' is outside the fixed Mantle allowlist ({string.Join(", ", AllowedInferenceRoutes)}).");
        }

        bool isResponses = route.EndsWith("/responses", StringComparison.Ordinal);
        string payload = isResponses
            ? BuildResponsesPayload(request)
            : BuildChatPayload(request);

        var uri = new Uri($"{BaseUrl}{route}");
        return _client.StreamPostSseAsync(uri, key, payload, route, isResponses, extraHeaders: null, cancellationToken);
    }

    private static string BuildChatPayload(ProviderTurnRequest request)
    {
        var messages = new List<object>();
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
            messages.Add(new { role = "system", content = request.SystemPrompt });

        foreach (var m in request.Messages)
        {
            if (m.ImagePngBytes is { Length: > 0 })
            {
                string b64 = Convert.ToBase64String(m.ImagePngBytes);
                messages.Add(new
                {
                    role = m.Role,
                    content = new object[]
                    {
                        new { type = "text", text = m.Text },
                        new { type = "image_url", image_url = new { url = $"data:image/png;base64,{b64}" } }
                    }
                });
            }
            else if (m.Role == "tool" && !string.IsNullOrEmpty(m.ToolCallId))
            {
                messages.Add(new { role = "tool", tool_call_id = m.ToolCallId, content = m.Text });
            }
            else if (m.Role == "assistant" && m.ToolCalls is { Count: > 0 })
            {
                messages.Add(new
                {
                    role = "assistant",
                    content = string.IsNullOrEmpty(m.Text) ? (string?)null : m.Text,
                    tool_calls = m.ToolCalls.Select(tc => new
                    {
                        id = tc.CallId,
                        type = "function",
                        function = new { name = tc.Name, arguments = tc.ArgumentsJson }
                    }).ToArray()
                });
            }
            else
            {
                messages.Add(new { role = m.Role, content = m.Text });
            }
        }

        var body = new Dictionary<string, object>
        {
            ["model"] = request.ModelId,
            ["stream"] = true,
            ["max_tokens"] = request.MaxTokens,
            ["messages"] = messages
        };

        if (request.Tools is { Count: > 0 })
        {
            body["tools"] = request.Tools.Select(t => new
            {
                type = "function",
                function = new
                {
                    name = t.Name,
                    description = t.Description,
                    parameters = JsonSerializer.Deserialize<JsonElement>(t.ParametersJsonSchema)
                }
            }).ToArray();
        }
        return JsonSerializer.Serialize(body);
    }

    private static string BuildResponsesPayload(ProviderTurnRequest request)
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
            ["stream"] = true,
            ["store"] = false,
            ["instructions"] = request.SystemPrompt,
            ["input"] = input
        };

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

    public static string ClassifyMantleError(HttpStatusCode status, string? errorCode, string rawMessage)
    {
        if (errorCode == "network_or_region")
            return $"Wrong region or DNS failure: {rawMessage}";
        return (int)status switch
        {
            401 => $"Expired or invalid Bedrock API key (401): {rawMessage}",
            403 => $"Access denied for region/model (403): {rawMessage}",
            404 => $"Wrong inference route or unavailable model (404): {rawMessage}",
            429 => $"Throttled by Bedrock Mantle (429): {rawMessage}",
            400 => $"Unsupported tool/image/parameter (400): {rawMessage}",
            _ => rawMessage
        };
    }

    private static async IAsyncEnumerable<ProviderStreamEvent> SingleErrorAsync(string code, string msg)
    {
        await Task.CompletedTask;
        yield return new ProviderStreamEvent("error", ErrorCode: code, ErrorMessage: msg);
    }

    public void Dispose() => _client.Dispose();
}
