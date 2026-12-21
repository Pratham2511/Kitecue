using System.Net.Http.Headers;
using System.Text.Json;
using Kitecue.Core;

namespace Kitecue.Providers;

public sealed record OpenRouterSettings(
    string DataCollectionPolicy = "deny", // "deny" or "allow"
    bool RequireParameters = true,
    bool AllowCloudAudio = false);

/// <summary>
/// Required OpenRouter provider adapter (https://openrouter.ai/api/v1).
/// Keeps its API key completely isolated from Bedrock Mantle and disables cloud audio unless explicitly opted in.
/// </summary>
public sealed class OpenRouterProvider : IModelProvider, IDisposable
{
    public const string AllowedHost = "openrouter.ai";
    public const string BaseUrl = "https://openrouter.ai/api/v1";

    private readonly ICredentialStore _credentials;
    private readonly CapabilityStore _capabilities;
    private readonly OpenAiCompatClient _client;
    private readonly IClock _clock;
    private readonly OpenRouterSettings _settings;

    public OpenRouterProvider(
        ICredentialStore credentials,
        CapabilityStore capabilities,
        IClock clock,
        OpenRouterSettings? settings = null,
        SessionUsageTracker? usage = null,
        HttpMessageHandler? customHandler = null)
    {
        _credentials = credentials;
        _capabilities = capabilities;
        _clock = clock;
        _settings = settings ?? new OpenRouterSettings();
        _client = new OpenAiCompatClient(AllowedHost, clock, usage, customHandler);
    }

    public string ProviderId => ProviderRegistry.OpenRouterId;
    public string DisplayName => "OpenRouter";
    public OpenAiCompatClient Client => _client;

    private string? GetApiKey() => _credentials.ReadSecret("openrouter_api_key");

    public async Task<IReadOnlyList<ProviderModelInfo>> ListModelsAsync(CancellationToken cancellationToken)
    {
        var uri = new Uri($"{BaseUrl}/models");
        var (ok, body, _, _, err) = await _client.GetJsonAsync(uri, GetApiKey(), maxSafeReadRetries: 2, cancellationToken).ConfigureAwait(false);
        if (!ok)
            throw new InvalidOperationException(err?.Message ?? "Failed to list OpenRouter models.");

        using var doc = JsonDocument.Parse(body);
        var list = new List<ProviderModelInfo>();
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var m in data.EnumerateArray())
        {
            string id = m.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
            if (string.IsNullOrEmpty(id)) continue;
            string name = m.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? id : id;

            var inputs = new List<string>();
            var outputs = new List<string>();
            if (m.TryGetProperty("architecture", out var arch) && arch.ValueKind == JsonValueKind.Object)
            {
                if (arch.TryGetProperty("input_modalities", out var im) && im.ValueKind == JsonValueKind.Array)
                    foreach (var x in im.EnumerateArray()) if (x.GetString() is { } s) inputs.Add(s);
                if (arch.TryGetProperty("output_modalities", out var om) && om.ValueKind == JsonValueKind.Array)
                    foreach (var x in om.EnumerateArray()) if (x.GetString() is { } s) outputs.Add(s);
            }

            var supportedParams = new List<string>();
            if (m.TryGetProperty("supported_parameters", out var sp) && sp.ValueKind == JsonValueKind.Array)
                foreach (var x in sp.EnumerateArray()) if (x.GetString() is { } s) supportedParams.Add(s);

            decimal? promptPrice = null;
            decimal? compPrice = null;
            if (m.TryGetProperty("pricing", out var pr) && pr.ValueKind == JsonValueKind.Object)
            {
                if (pr.TryGetProperty("prompt", out var pp) && decimal.TryParse(pp.ToString(), out var pd))
                    promptPrice = pd * 1_000_000m;
                if (pr.TryGetProperty("completion", out var cp) && decimal.TryParse(cp.ToString(), out var cd))
                    compPrice = cd * 1_000_000m;
            }

            list.Add(new ProviderModelInfo(id, name, inputs, outputs, supportedParams, promptPrice, compPrice));
        }
        return list;
    }

    public async Task<CapabilityProbeResult> ProbeCapabilityAsync(string modelId, ModelRole role, CancellationToken cancellationToken)
    {
        var key = GetApiKey();
        if (string.IsNullOrWhiteSpace(key))
        {
            return new CapabilityProbeResult(role, CapabilityStatus.Unavailable,
                "OpenRouter API key is not configured. Enter it in Settings → Models.", 0);
        }

        var res = await CapabilityProber.RunProbeAsync(this, modelId, role, _clock, cancellationToken).ConfigureAwait(false);
        var cacheKey = new CapabilityCacheKey(
            ProviderId, CapabilityStore.ComputeAccountHash(key), "global", modelId, "/api/v1/chat/completions", "v1");
        _capabilities.SetRoleStatus(cacheKey, role, res.Status, res.EffectiveRoute ?? "/api/v1/chat/completions", res.EffectiveModel,
            res.Status == CapabilityStatus.VerifiedForRole ? null : res.Message, _clock.UtcNow);
        return res;
    }

    public IAsyncEnumerable<ProviderStreamEvent> StreamTurnAsync(ProviderTurnRequest request, CancellationToken cancellationToken)
    {
        var key = GetApiKey();
        if (string.IsNullOrWhiteSpace(key))
            return SingleErrorAsync("missing_key", "OpenRouter API key is not set.");

        var payload = BuildChatCompletionPayload(request, _settings);
        var uri = new Uri($"{BaseUrl}/chat/completions");
        var headers = new Dictionary<string, string>
        {
            ["X-Title"] = "Kitecue Desktop Assistant"
        };
        return _client.StreamPostSseAsync(uri, key, payload, "/api/v1/chat/completions", isResponsesDialect: false, headers, cancellationToken);
    }

    public async Task<IReadOnlyList<string>> ListTranscriptionModelsAsync(CancellationToken cancellationToken)
    {
        EnsureCloudAudioOptIn();
        var (ok, body, _, _, err) = await _client.GetJsonAsync(
            new Uri($"{BaseUrl}/audio/transcriptions/models"), GetApiKey(), 1, cancellationToken).ConfigureAwait(false);
        if (!ok) throw new InvalidOperationException(err?.Message ?? "Failed to list transcription models.");
        return ParseModelIds(body);
    }

    public async Task<IReadOnlyList<string>> ListSpeechModelsAsync(CancellationToken cancellationToken)
    {
        EnsureCloudAudioOptIn();
        var (ok, body, _, _, err) = await _client.GetJsonAsync(
            new Uri($"{BaseUrl}/audio/speech/models"), GetApiKey(), 1, cancellationToken).ConfigureAwait(false);
        if (!ok) throw new InvalidOperationException(err?.Message ?? "Failed to list speech models.");
        return ParseModelIds(body);
    }

    private void EnsureCloudAudioOptIn()
    {
        if (!_settings.AllowCloudAudio)
            throw new InvalidOperationException("OpenRouter cloud audio is disabled (local-only mode). Enable explicit audio opt-in in Settings → Voice.");
    }

    private static IReadOnlyList<string> ParseModelIds(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var ids = new List<string>();
        if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in data.EnumerateArray())
            {
                if (item.TryGetProperty("id", out var idEl) && idEl.GetString() is { } id)
                    ids.Add(id);
            }
        }
        return ids;
    }

    internal static string BuildChatCompletionPayload(ProviderTurnRequest request, OpenRouterSettings settings)
    {
        var messages = new List<object>();
        if (!string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            messages.Add(new { role = "system", content = request.SystemPrompt });
        }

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

        bool requireParams = request.RequireParameters && settings.RequireParameters && request.Tools is { Count: > 0 };
        var providerObj = new Dictionary<string, object>
        {
            ["data_collection"] = request.DataCollectionPolicy ?? settings.DataCollectionPolicy
        };
        if (requireParams) providerObj["require_parameters"] = true;
        body["provider"] = providerObj;

        return JsonSerializer.Serialize(body);
    }

    private static async IAsyncEnumerable<ProviderStreamEvent> SingleErrorAsync(string code, string msg)
    {
        await Task.CompletedTask;
        yield return new ProviderStreamEvent("error", ErrorCode: code, ErrorMessage: msg);
    }

    public void Dispose() => _client.Dispose();
}
