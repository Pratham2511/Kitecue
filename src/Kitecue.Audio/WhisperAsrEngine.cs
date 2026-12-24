using System.Security.Cryptography;
using System.Text;
using Kitecue.Core;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace Kitecue.Audio;

public sealed record WhisperModelCatalogEntry(
    string Id,
    string FileName,
    string DisplayName,
    long ExpectedSizeBytes,
    string ExpectedSha256,
    string DownloadUrl,
    string License);

public static class WhisperModelCatalog
{
    public static readonly WhisperModelCatalogEntry BaseEnQ5 = new(
        Id: "whisper-base.en-q5_1",
        FileName: "ggml-base.en-q5_1.bin",
        DisplayName: "Whisper Base English (Q5_1, ~57 MB)",
        ExpectedSizeBytes: 59_721_011,
        ExpectedSha256: "4baf70dd0d7c4247ba2b81fafd9c01005ac77c2f9ef064e00dcf195d0e2fdd2f",
        DownloadUrl: "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.en-q5_1.bin",
        License: "MIT");

    public static readonly WhisperModelCatalogEntry SmallEnQ5 = new(
        Id: "whisper-small.en-q5_1",
        FileName: "ggml-small.en-q5_1.bin",
        DisplayName: "Whisper Small English (Q5_1, ~181 MB)",
        ExpectedSizeBytes: 190_098_681,
        ExpectedSha256: "bfdff4894dcb76bbf647d56263ea2a96645423f1669176f4844a1bf8e478ad30",
        DownloadUrl: "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-small.en-q5_1.bin",
        License: "MIT");

    public static IReadOnlyList<WhisperModelCatalogEntry> All => [BaseEnQ5, SmallEnQ5];
}

public sealed class WhisperModelManager
{
    private readonly string _modelsDirectory;

    public WhisperModelManager(string modelsDirectory)
    {
        _modelsDirectory = modelsDirectory;
        Directory.CreateDirectory(_modelsDirectory);
    }

    public string GetModelPath(WhisperModelCatalogEntry entry)
        => Path.Combine(_modelsDirectory, entry.FileName);

    public bool IsModelInstalledAndValid(WhisperModelCatalogEntry entry)
    {
        string path = GetModelPath(entry);
        if (!File.Exists(path)) return false;
        var fi = new FileInfo(path);
        if (fi.Length != entry.ExpectedSizeBytes) return false;
        return string.Equals(ComputeSha256(path), entry.ExpectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<string> DownloadAndVerifyAsync(
        WhisperModelCatalogEntry entry,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        string target = GetModelPath(entry);
        if (IsModelInstalledAndValid(entry))
        {
            progress?.Report(1.0);
            return target;
        }

        string tempPath = target + ".part";
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        using var resp = await http.GetAsync(entry.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        long total = resp.Content.Headers.ContentLength ?? entry.ExpectedSizeBytes;
        await using (var src = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        await using (var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            var buf = new byte[81920];
            long copied = 0;
            int read;
            while ((read = await src.ReadAsync(buf, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                copied += read;
                if (total > 0) progress?.Report((double)copied / total);
            }
        }

        string actualSha = ComputeSha256(tempPath);
        if (!string.Equals(actualSha, entry.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(tempPath);
            throw new InvalidDataException($"Checksum mismatch for {entry.FileName}: expected {entry.ExpectedSha256}, got {actualSha}.");
        }

        File.Move(tempPath, target, overwrite: true);
        progress?.Report(1.0);
        return target;
    }

    public bool RemoveModel(WhisperModelCatalogEntry entry)
    {
        string path = GetModelPath(entry);
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }

    public static string ComputeSha256(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }
}

public enum WhisperBackendPreference
{
    Cpu,
    VulkanThenCpu
}

public sealed class WhisperAsrEngine : IAsr
{
    private readonly WhisperFactory _factory;
    private readonly SemaphoreSlim _decodeLock = new(1, 1);
    private readonly IClock _clock;
    private readonly string _language;
    private bool _disposed;

    public WhisperAsrEngine(
        string modelPath,
        IClock clock,
        WhisperBackendPreference backend = WhisperBackendPreference.Cpu,
        string language = "en")
    {
        if (!File.Exists(modelPath))
            throw new FileNotFoundException("Whisper model file not found.", modelPath);

        _clock = clock;
        _language = language;
        ModelName = Path.GetFileName(modelPath);

        if (backend == WhisperBackendPreference.VulkanThenCpu)
        {
            RuntimeOptions.RuntimeLibraryOrder = [RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx];
            EngineId = "whisper.cpp-vulkan";
        }
        else
        {
            RuntimeOptions.RuntimeLibraryOrder = [RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx];
            EngineId = "whisper.cpp-cpu";
        }

        _factory = WhisperFactory.FromPath(modelPath);
        IsReady = true;
    }

    public string EngineId { get; }
    public string ModelName { get; }
    public bool IsReady { get; private set; }
    public bool ShortCommands { get; init; }

    public async Task<SpeechTranscript> TranscribeAsync(
        ReadOnlyMemory<float> samples16kMono,
        IReadOnlyList<string>? vocabularyBias,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _decodeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        var startMono = _clock.MonotonicNow;
        try
        {
            var builder = _factory.CreateBuilder()
                .WithLanguage(_language)
                .WithThreads(Math.Max(2, Math.Min(6, Environment.ProcessorCount / 2)))
                .WithNoContext();

            // Whisper encoder positions are 20 ms each. Keep padding around short commands.
            if (ShortCommands && samples16kMono.Length < 16000 * 18)
                builder = builder.WithAudioContextSize(Math.Clamp((samples16kMono.Length / 320 + 160 + 63) / 64 * 64, 384, 1500));

            if (vocabularyBias is { Count: > 0 })
            {
                builder = builder.WithPrompt(string.Join(", ", vocabularyBias));
            }

            await using var processor = builder.Build();
            var sb = new StringBuilder();
            double probSum = 0;
            int segCount = 0;

            await foreach (var seg in processor.ProcessAsync(samples16kMono, cancellationToken).ConfigureAwait(false))
            {
                string t = seg.Text.Trim();
                // Filter common whisper silence hallucinations
                if (string.IsNullOrEmpty(t) ||
                    t.Equals("[BLANK_AUDIO]", StringComparison.OrdinalIgnoreCase) ||
                    t.Equals("(silence)", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(t);
                probSum += seg.Probability;
                segCount++;
            }

            string raw = sb.ToString().Trim();
            double conf = segCount > 0 ? probSum / segCount : 0.0;
            string filtered = SpeechTranscriptFilter.CleanAndFilter(raw, conf) ?? string.Empty;
            string normalized = LocalIntentParser.Normalize(filtered);
            return new SpeechTranscript(filtered, normalized, true, conf, startMono, _clock.MonotonicNow, EngineId);
        }
        finally
        {
            _decodeLock.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;
        IsReady = false;
        _factory.Dispose();
        _decodeLock.Dispose();
        return ValueTask.CompletedTask;
    }
}
