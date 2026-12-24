using System.IO;
using System.Text.Json;
using Kitecue.Core;

namespace Kitecue.App;

public sealed class KitecueSettings
{
    public int VoiceSettingsVersion { get; set; }
    public int BudgetDefaultsVersion { get; set; } = 1;
    public bool SpeakReplies { get; set; }
    public bool SetupCompleted { get; set; }
    public int SetupStepCompleted { get; set; }
    public string Language { get; set; } = "en";
    public string TalkHotkeyLabel { get; set; } = "Ctrl+Alt+Space";
    public string StopHotkeyLabel { get; set; } = "Ctrl+Alt+Backspace";
    public string? SelectedMicDeviceId { get; set; }
    public string? SelectedMicName { get; set; }
    public string SelectedVoiceName { get; set; } = "Microsoft David Desktop";
    public string SelectedAsrModel { get; set; } = "ggml-base.en-q5_1.bin";
    public string WhisperBackend { get; set; } = "Cpu"; // "Cpu" or "VulkanThenCpu"
    public string CustomVocabulary { get; set; } = "Kitecue, Notepad, Calculator, Explorer, Edge, Chrome";
    public bool LocalOnlyMode { get; set; } = true;
    public bool AllowOpenRouterCloudAudio { get; set; }
    public string ActivePlannerProvider { get; set; } = "local"; // "local", "openrouter", "bedrock-mantle", "chatgpt"
    public string ChatGptModelId { get; set; } = "";
    public string OpenRouterModelId { get; set; } = "openai/gpt-4o-mini";
    public string OpenRouterDataCollection { get; set; } = "deny";
    public string MantleRegion { get; set; } = "us-east-1";
    public string MantleModelId { get; set; } = "";
    public string MantleRouteOverride { get; set; } = "";
    public string ModelReasoningEffort { get; set; } = "Auto";
    public PointerSpeed PointerSpeed { get; set; } = PointerSpeed.Balanced;
    public bool SessionRoutineAllowed { get; set; }
    public SessionPermissionMode PermissionMode { get; set; } = SessionPermissionMode.SelectedApps;
    public string AllowedAppsCsv { get; set; } = "Notepad, CalculatorApp, explorer, msedge, chrome, Kitecue";
    public int MaxActionsPerTask { get; set; } = 40;
    public int MaxProviderRequestsPerTask { get; set; } = 50;
    public int MaxTaskDurationSeconds { get; set; } = 300;
    public int SpeechPauseMs { get; set; } = 1400;
    public string ListeningMode { get; set; } = "ContinuousEchoGated"; // "ClickToTalk", "PushToTalk", "ContinuousEchoGated"
    public string InteractionModeOverride { get; set; } = "Auto"; // "Auto", "Ask", "Show", "Do"
    public string? KdenliveInstallOverride { get; set; }
    public int ProxyBudgetMb { get; set; } = 1024;
    public bool CreateBackupsBeforeEdit { get; set; } = true;
    public int MaxSessionRequests { get; set; } = 100;
    public decimal MaxSessionCostUsd { get; set; } = 2.00m;

    public string[] GetAllowedAppsList() =>
        AllowedAppsCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public string GetActiveModelId() => ActivePlannerProvider switch
    {
        "chatgpt" => ChatGptModelId,
        "openrouter" => OpenRouterModelId,
        "bedrock-mantle" => MantleModelId,
        _ => ""
    };
}

/// <summary>
/// Persists non-secret Kitecue settings under %LOCALAPPDATA%\Kitecue\settings.json.
/// API keys are NEVER stored here (strictly stored in Windows DPAPI blobs via DpapiCredentialStore).
/// </summary>
public static class SettingsStore
{
    public static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Kitecue");

    public static string SettingsPath => Path.Combine(DataDirectory, "settings.json");

    private static bool _routineGrant;
    public static void EndGrant() => _routineGrant = false;

    internal static bool ApplyOneTimeUpgrades(KitecueSettings s, bool hasBudgetVersionField = true)
    {
        bool changed = false;
        if (!string.Equals(s.Language, "en", StringComparison.Ordinal))
        {
            s.Language = "en";
            changed = true;
        }
        if (string.Equals(s.SelectedAsrModel, "ggml-small-q5_1.bin", StringComparison.OrdinalIgnoreCase))
        {
            s.SelectedAsrModel = "ggml-small.en-q5_1.bin";
            changed = true;
        }
        if (string.IsNullOrWhiteSpace(s.ModelReasoningEffort) ||
            s.ModelReasoningEffort.Equals("balanced", StringComparison.OrdinalIgnoreCase) ||
            s.ModelReasoningEffort.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            if (s.ModelReasoningEffort != "Auto")
            {
                s.ModelReasoningEffort = "Auto";
                changed = true;
            }
        }
        if (!hasBudgetVersionField || s.BudgetDefaultsVersion < 1)
        {
            if (s.MaxActionsPerTask is 10 or 20) s.MaxActionsPerTask = 40;
            if (s.MaxProviderRequestsPerTask == 25) s.MaxProviderRequestsPerTask = 50;
            if (s.MaxTaskDurationSeconds == 120) s.MaxTaskDurationSeconds = 300;
            s.BudgetDefaultsVersion = 1;
            changed = true;
        }
        return changed;
    }

    public static KitecueSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                string raw = File.ReadAllText(SettingsPath);
                bool hasBudgetVer = false;
                try
                {
                    using var doc = JsonDocument.Parse(raw);
                    hasBudgetVer = doc.RootElement.ValueKind == JsonValueKind.Object &&
                                   doc.RootElement.TryGetProperty("BudgetDefaultsVersion", out _);
                }
                catch { }
                var s = JsonSerializer.Deserialize<KitecueSettings>(raw);
                if (s is not null)
                {
                    // A retired provider must never silently send a request to a different service.
                    if (s.ActivePlannerProvider == "gemini")
                    {
                        s.ActivePlannerProvider = "local";
                        s.LocalOnlyMode = true;
                    }
                    if (s.VoiceSettingsVersion < 5)
                    {
                        s.ListeningMode = "ContinuousEchoGated";
                        s.SpeakReplies = false;
                        s.VoiceSettingsVersion = 5;
                    }
                    bool upgraded = ApplyOneTimeUpgrades(s, hasBudgetVer);
                    if (s.PermissionMode == SessionPermissionMode.AllowRoutineAcrossApps)
                        s.PermissionMode = SessionPermissionMode.SelectedApps;
                    if (upgraded)
                    {
                        try { Save(s); } catch { }
                    }
                    s.SessionRoutineAllowed = _routineGrant;
                    if (_routineGrant) s.PermissionMode = SessionPermissionMode.AllowRoutineAcrossApps;
                    return s;
                }
            }
        }
        catch { }
        return new KitecueSettings();
    }

    public static void Save(KitecueSettings settings)
    {
        settings.VoiceSettingsVersion = 5;
        settings.BudgetDefaultsVersion = Math.Max(1, settings.BudgetDefaultsVersion);
        _routineGrant = settings.PermissionMode == SessionPermissionMode.AllowRoutineAcrossApps;
        var persisted = JsonSerializer.Deserialize<KitecueSettings>(JsonSerializer.Serialize(settings))!;
        persisted.SessionRoutineAllowed = false;
        if (_routineGrant) persisted.PermissionMode = SessionPermissionMode.SelectedApps;
        Directory.CreateDirectory(DataDirectory);
        string tmp = SettingsPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(persisted, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, SettingsPath, overwrite: true);
    }

    public static void WipeAllLocalData()
    {
        if (Directory.Exists(DataDirectory))
        {
            foreach (var f in Directory.EnumerateFiles(DataDirectory, "*", SearchOption.AllDirectories))
            {
                try { File.Delete(f); } catch { }
            }
        }
    }
}
