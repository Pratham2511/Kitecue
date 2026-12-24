using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kitecue.Core;

namespace Kitecue.Providers;

public sealed record CapabilityCacheKey(
    string ProviderId,
    string AccountHash,
    string Region,
    string ModelId,
    string EndpointPath,
    string Version)
{
    public string ToStorageKey()
        => $"{ProviderId}|{AccountHash}|{Region}|{ModelId}|{EndpointPath}|{Version}";
}

public sealed record StoredCapabilityEntry(
    string ProviderId,
    string AccountHash,
    string Region,
    string ModelId,
    string EndpointPath,
    string Version,
    Dictionary<ModelRole, CapabilityStatus> RoleStatuses,
    string? EffectiveRoute = null,
    string? EffectiveModel = null,
    string? LastError = null,
    DateTimeOffset LastCheckedUtc = default,
    bool? SupportsEffortNone = null,
    IReadOnlyList<string>? SupportedReasoningEfforts = null);

/// <summary>
/// Persists verified model capabilities and working routes per
/// (provider, account hash, region, model, endpoint, version) without storing any secrets.
/// </summary>
public sealed class CapabilityStore
{
    private readonly string _filePath;
    private readonly object _gate = new();
    private Dictionary<string, StoredCapabilityEntry> _entries = new(StringComparer.Ordinal);

    public CapabilityStore(string? dataDir = null)
    {
        var root = dataDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Kitecue");
        Directory.CreateDirectory(root);
        _filePath = Path.Combine(root, "capabilities.json");
        Load();
    }

    public static string ComputeAccountHash(string? apiKey, string region = "global")
    {
        if (string.IsNullOrEmpty(apiKey)) return "none";
        byte[] bytes = Encoding.UTF8.GetBytes($"{region}:{apiKey}");
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()[..16];
    }

    public StoredCapabilityEntry? Get(CapabilityCacheKey key)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(key.ToStorageKey(), out var entry) ? entry : null;
        }
    }

    public CapabilityStatus GetRoleStatus(CapabilityCacheKey key, ModelRole role)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(key.ToStorageKey(), out var entry) &&
                entry.RoleStatuses.TryGetValue(role, out var status))
            {
                return status;
            }
            return CapabilityStatus.Unknown;
        }
    }

    public string? FindVerifiedRoute(string providerId, string accountHash, string region, string modelId)
    {
        lock (_gate)
        {
            return _entries.Values
                .Where(e => e.ProviderId == providerId
                            && e.AccountHash == accountHash
                            && e.Region == region
                            && e.ModelId == modelId
                            && !string.IsNullOrEmpty(e.EffectiveRoute))
                .OrderByDescending(e => e.LastCheckedUtc)
                .Select(e => e.EffectiveRoute)
                .FirstOrDefault();
        }
    }

    public bool? GetSupportsEffortNone(CapabilityCacheKey key)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(key.ToStorageKey(), out var entry) ? entry.SupportsEffortNone : null;
        }
    }

    public void SetReasoningSupport(
        CapabilityCacheKey key,
        bool? supportsEffortNone,
        IReadOnlyList<string>? supportedReasoningEfforts = null,
        DateTimeOffset? checkedAtUtc = null)
    {
        lock (_gate)
        {
            string sk = key.ToStorageKey();
            if (!_entries.TryGetValue(sk, out var existing))
            {
                existing = new StoredCapabilityEntry(
                    key.ProviderId,
                    key.AccountHash,
                    key.Region,
                    key.ModelId,
                    key.EndpointPath,
                    key.Version,
                    new Dictionary<ModelRole, CapabilityStatus>(),
                    key.EndpointPath,
                    key.ModelId,
                    null,
                    checkedAtUtc ?? DateTimeOffset.UtcNow);
            }
            _entries[sk] = existing with
            {
                SupportsEffortNone = supportsEffortNone ?? existing.SupportsEffortNone,
                SupportedReasoningEfforts = supportedReasoningEfforts ?? existing.SupportedReasoningEfforts,
                LastCheckedUtc = checkedAtUtc ?? existing.LastCheckedUtc
            };
            SaveUnlocked();
        }
    }

    public void SetRoleStatus(
        CapabilityCacheKey key,
        ModelRole role,
        CapabilityStatus status,
        string? effectiveRoute = null,
        string? effectiveModel = null,
        string? error = null,
        DateTimeOffset? checkedAtUtc = null)
    {
        lock (_gate)
        {
            string sk = key.ToStorageKey();
            if (!_entries.TryGetValue(sk, out var existing))
            {
                existing = new StoredCapabilityEntry(
                    key.ProviderId,
                    key.AccountHash,
                    key.Region,
                    key.ModelId,
                    key.EndpointPath,
                    key.Version,
                    new Dictionary<ModelRole, CapabilityStatus>(),
                    effectiveRoute,
                    effectiveModel,
                    error,
                    checkedAtUtc ?? DateTimeOffset.UtcNow);
            }
            existing.RoleStatuses[role] = status;
            _entries[sk] = existing with
            {
                EffectiveRoute = effectiveRoute ?? existing.EffectiveRoute,
                EffectiveModel = effectiveModel ?? existing.EffectiveModel,
                LastError = error,
                LastCheckedUtc = checkedAtUtc ?? DateTimeOffset.UtcNow
            };
            SaveUnlocked();
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_filePath)) return;
            var json = File.ReadAllText(_filePath);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, StoredCapabilityEntry>>(json);
            if (loaded is not null) _entries = loaded;
        }
        catch
        {
            _entries = new Dictionary<string, StoredCapabilityEntry>(StringComparer.Ordinal);
        }
    }

    private void SaveUnlocked()
    {
        try
        {
            string tmp = _filePath + ".tmp";
            string json = JsonSerializer.Serialize(_entries, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(tmp, json);
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch
        {
            // Non-fatal persistence failure
        }
    }
}
