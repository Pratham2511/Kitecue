using Kitecue.Core;

namespace Kitecue.Providers;

/// <summary>
/// Resolves independent model capabilities (Chat, Streaming, StructuredOutput, Tools, MultiTurnTools, Vision, DesktopControl)
/// from cached verified probes and live harmless probes.
/// A successful chat response alone never marks DesktopControl verified; conversely, a text-only model with verified
/// multi-turn tool calling CAN control the desktop via structured UI Automation observations.
/// </summary>
public sealed class ModelCapabilityResolver
{
    private readonly CapabilityStore _store;
    private readonly IClock _clock;

    public ModelCapabilityResolver(CapabilityStore store, IClock clock)
    {
        _store = store;
        _clock = clock;
    }

    public ModelCapabilityProfile GetCachedProfile(
        string providerId,
        string accountHash,
        string region,
        string modelId,
        string endpointPath)
    {
        var key = new CapabilityCacheKey(providerId, accountHash, region, modelId, endpointPath, "v1");
        var entry = _store.Get(key);
        var chat = _store.GetRoleStatus(key, ModelRole.Chat);
        var planner = _store.GetRoleStatus(key, ModelRole.Planner);
        var vision = _store.GetRoleStatus(key, ModelRole.Vision);

        var desktop = planner == CapabilityStatus.VerifiedForRole
            ? CapabilityStatus.Listed
            : (planner == CapabilityStatus.Unavailable ? CapabilityStatus.Unavailable : CapabilityStatus.Unknown);

        string summary = BuildSummary(chat, planner, vision, desktop, entry?.LastError);
        return new ModelCapabilityProfile(
            providerId, modelId,
            Chat: chat,
            Streaming: chat,
            StructuredOutput: planner,
            Tools: planner,
            MultiTurnTools: planner,
            Vision: vision,
            DesktopControl: desktop,
            Summary: summary,
            CheckedAtUtc: entry?.LastCheckedUtc ?? default);
    }

    public async Task<ModelCapabilityProfile> ProbeAllAsync(
        IModelProvider provider,
        string modelId,
        bool includeVisionProbe,
        CancellationToken ct)
    {
        var chatRes = await provider.ProbeCapabilityAsync(modelId, ModelRole.Chat, ct).ConfigureAwait(false);
        if (chatRes.Status != CapabilityStatus.VerifiedForRole)
        {
            bool throttled = chatRes.Message.Contains("429", StringComparison.Ordinal) ||
                             chatRes.Message.Contains("throttled", StringComparison.OrdinalIgnoreCase) ||
                             chatRes.Message.Contains("rate", StringComparison.OrdinalIgnoreCase);
            return new ModelCapabilityProfile(
                provider.ProviderId, modelId,
                Chat: CapabilityStatus.Unavailable,
                Streaming: CapabilityStatus.Unavailable,
                StructuredOutput: CapabilityStatus.Unknown,
                Tools: CapabilityStatus.Unknown,
                MultiTurnTools: CapabilityStatus.Unknown,
                Vision: CapabilityStatus.Unknown,
                DesktopControl: CapabilityStatus.Unavailable,
                Summary: throttled
                    ? "Provider rate-limited (429). Wait a moment or pick another model — your key/account does not need to be re-entered."
                    : chatRes.Message,
                CheckedAtUtc: _clock.UtcNow);
        }

        var toolRes = await provider.ProbeCapabilityAsync(modelId, ModelRole.Planner, ct).ConfigureAwait(false);
        CapabilityProbeResult visionRes = includeVisionProbe && provider.ProviderId != "gemini"
            ? await provider.ProbeCapabilityAsync(modelId, ModelRole.Vision, ct).ConfigureAwait(false)
            : new CapabilityProbeResult(ModelRole.Vision, CapabilityStatus.Unknown, "Vision not probed.", 0);

        var desktopStatus = toolRes.Status == CapabilityStatus.VerifiedForRole
            ? CapabilityStatus.Listed
            : CapabilityStatus.Unavailable;

        string summary = BuildSummary(chatRes.Status, toolRes.Status, visionRes.Status, desktopStatus,
            toolRes.Status != CapabilityStatus.VerifiedForRole ? toolRes.Message : null);

        return new ModelCapabilityProfile(
            provider.ProviderId, modelId,
            Chat: chatRes.Status,
            Streaming: chatRes.Status,
            StructuredOutput: toolRes.Status,
            Tools: toolRes.Status,
            MultiTurnTools: toolRes.Status,
            Vision: visionRes.Status,
            DesktopControl: desktopStatus,
            Summary: summary,
            CheckedAtUtc: _clock.UtcNow);
    }

    private static string BuildSummary(
        CapabilityStatus chat, CapabilityStatus tools, CapabilityStatus vision, CapabilityStatus desktop, string? error)
    {
        if (desktop == CapabilityStatus.Listed) return "Multi-turn tools verified. Desktop actions supported, not tested on this PC.";
        if (desktop == CapabilityStatus.VerifiedForRole && vision == CapabilityStatus.VerifiedForRole)
            return "Verified for Desktop Control (UIA + Vision + Multi-turn Tools).";
        if (desktop == CapabilityStatus.VerifiedForRole)
            return "Verified for Desktop Control via UI Automation (text + multi-turn tools).";
        if (chat == CapabilityStatus.VerifiedForRole && tools == CapabilityStatus.Unavailable)
            return string.IsNullOrWhiteSpace(error) ? "Chat verified; desktop tool calling unavailable for this model." : $"Chat verified; desktop control unavailable: {error}";
        if (chat == CapabilityStatus.VerifiedForRole)
            return "Chat verified; run capability check to verify desktop tools and vision.";
        return string.IsNullOrWhiteSpace(error) ? "Not checked yet." : error;
    }
}

public sealed record ActiveProviderSelection(
    string ProviderId,
    string ModelId,
    string Region,
    string OpenRouterDataCollection,
    bool AllowOpenRouterCloudAudio,
    string MantleRouteOverride);

/// <summary>
/// Resolves the user's selected provider without ever silently substituting a different provider or model.
/// </summary>
public sealed class ProviderAgentAdapter : IDisposable
{
    private readonly ICredentialStore _credentials;
    private readonly CapabilityStore _capStore;
    private readonly IClock _clock;
    private readonly SessionUsageTracker _usage;
    private readonly List<IDisposable> _disposables = new();

    public ProviderAgentAdapter(
        ICredentialStore credentials,
        CapabilityStore capStore,
        IClock clock,
        SessionUsageTracker? usage = null)
    {
        _credentials = credentials;
        _capStore = capStore;
        _clock = clock;
        _usage = usage ?? new SessionUsageTracker();
        Resolver = new ModelCapabilityResolver(capStore, clock);
    }

    public SessionUsageTracker Usage => _usage;
    public ModelCapabilityResolver Resolver { get; }

    public (IModelProvider? Provider, string AccountHash, string Region, string EndpointPath, string? Error) Resolve(ActiveProviderSelection sel)
    {
        switch (sel.ProviderId)
        {
            case "chatgpt":
            {
                var plan = new ChatGptPlan(_credentials, _capStore, _clock, _usage);
                if (!plan.Connected)
                    return (null, "none", "chatgpt", "/v1/responses", plan.Status);
                if (string.IsNullOrWhiteSpace(sel.ModelId))
                    return (null, plan.AccountHash, "chatgpt", "/v1/responses", "Select a ChatGPT model in Settings → Models.");
                return (plan, plan.AccountHash, "chatgpt", "/v1/responses", null);
            }
            case "openrouter":
            {
                string? key = _credentials.ReadSecret("openrouter_api_key");
                if (string.IsNullOrWhiteSpace(key))
                    return (null, "none", "global", "/api/v1/chat/completions", "OpenRouter API key is not configured. Save it in Settings → Models.");
                if (string.IsNullOrWhiteSpace(sel.ModelId))
                    return (null, "none", "global", "/api/v1/chat/completions", "Enter an OpenRouter Model ID in Settings → Models.");
                var orP = new OpenRouterProvider(_credentials, _capStore, _clock,
                    new OpenRouterSettings(sel.OpenRouterDataCollection, true, sel.AllowOpenRouterCloudAudio), _usage);
                _disposables.Add(orP);
                return (orP, CapabilityStore.ComputeAccountHash(key), "global", "/api/v1/chat/completions", null);
            }
            case "bedrock-mantle":
            {
                string? key = _credentials.ReadSecret("bedrock_mantle_api_key");
                var (valid, err) = BedrockMantleProvider.ValidateBedrockBearerKey(key);
                if (!valid)
                    return (null, "none", sel.Region, "/v1/chat/completions", err);
                if (string.IsNullOrWhiteSpace(sel.ModelId))
                    return (null, "none", sel.Region, "/v1/chat/completions", "Enter a Bedrock Mantle Model ID in Settings → Models.");
                string region = BedrockMantleProvider.SupportedRegions.Contains(sel.Region, StringComparer.OrdinalIgnoreCase)
                    ? sel.Region : "us-east-1";
                var mP = new BedrockMantleProvider(region, _credentials, _capStore, _clock, _usage);
                _disposables.Add(mP);
                string hash = CapabilityStore.ComputeAccountHash(key, region);
                string route = !string.IsNullOrWhiteSpace(sel.MantleRouteOverride)
                    ? sel.MantleRouteOverride
                    : (_capStore.FindVerifiedRoute(ProviderRegistry.BedrockMantleId, hash, region, sel.ModelId) ?? "/v1/chat/completions");
                return (mP, hash, region, route, null);
            }
            default:
                return (null, "none", "local", "local", "Local-only mode is active. Select an AI provider in Settings → Models for full AI desktop control.");
        }
    }

    public void Dispose()
    {
        foreach (var d in _disposables) { try { d.Dispose(); } catch { } }
        _disposables.Clear();
    }
}
