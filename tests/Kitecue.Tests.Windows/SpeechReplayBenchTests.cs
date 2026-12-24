using System.Diagnostics;
using System.IO;
using System.Speech.Synthesis;
using Kitecue.Audio;
using Kitecue.Core;
using Xunit;

namespace Kitecue.Tests.Windows;

/// <summary>
/// Offline opt-in speech replay benchmark validating two-clause English utterances separated by
/// 350 ms, 750 ms, and 1100 ms pauses through the bundled Silero VAD and Whisper small CPU engines.
/// Gated behind KITECUE_RUN_SPEECH_BENCH=1 to keep default test runs fast.
/// </summary>
public sealed class SpeechReplayBenchTests(ITestOutputHelper output)
{
    private const string OptInEnvVar = "KITECUE_RUN_SPEECH_BENCH";
    private const int SampleRate16k = 16000;
    private const int RealisticFrameSamples = 320; // 20 ms WASAPI shared-mode frame at 16 kHz
    private const int TrailingSilenceMs = 1400;

    private const string Clause1Text = "Open the project settings";
    private const string Clause2Text = "and export the final report";

    private static readonly string[] Clause1Keywords = ["open", "project", "settings"];
    private static readonly string[] Clause2Keywords = ["export", "final", "report"];
    private static readonly int[] InterClauseSilenceMsValues = [350, 750, 1100];

    [Fact]
    [Trait("Category", "SpeechBench")]
    public async Task TwoClauseReplay_With350_750_1100msSilences_PreservesBothClausesInOrder()
    {
        bool optedIn = string.Equals(
            Environment.GetEnvironmentVariable(OptInEnvVar),
            "1",
            StringComparison.Ordinal);
        Assert.SkipWhen(!optedIn, $"Offline speech replay benchmark is opt-in. Set {OptInEnvVar}=1 to run.");

        string repoRoot = FindRepoRoot();
        string sileroPath = Path.Combine(repoRoot, "assets", "models", "silero_vad.onnx");
        string whisperSmallPath = Path.Combine(repoRoot, ".build", "models", "ggml-small.en-q5_1.bin");
        string modelsDir = Path.GetDirectoryName(whisperSmallPath)!;

        Assert.True(File.Exists(sileroPath), $"Bundled Silero VAD model not found at '{sileroPath}'.");
        Assert.True(File.Exists(whisperSmallPath), $"English-only Whisper small model not found at '{whisperSmallPath}'.");

        var voices = DiscoverInstalledEnglishVoices();
        Assert.NotEmpty(voices);

        var clock = new SystemClock();
        var modelLoadSw = Stopwatch.StartNew();
        using var vad = new SileroVadEngine(sileroPath);
        await using var asr = new WhisperAsrEngine(
            whisperSmallPath,
            clock,
            WhisperBackendPreference.Cpu,
            language: "en")
        {
            ShortCommands = false
        };
        modelLoadSw.Stop();

        string headerLine =
            $"Loaded Silero VAD + Whisper small CPU ({asr.ModelName}) from '{modelsDir}' in {modelLoadSw.ElapsedMilliseconds} ms. " +
            $"Voices ({voices.Count}): {string.Join(", ", voices)}";
        Report(headerLine);

        var failures = new List<string>();
        var ct = TestContext.Current.CancellationToken;

        foreach (string voiceName in voices)
        {
            float[] clause1Pcm = SynthesizeClauseToTrimmed16kMono(voiceName, Clause1Text);
            float[] clause2Pcm = SynthesizeClauseToTrimmed16kMono(voiceName, Clause2Text);

            double clause1Ms = clause1Pcm.Length / 16.0;
            double clause2Ms = clause2Pcm.Length / 16.0;

            foreach (int gapMs in InterClauseSilenceMsValues)
            {
                ct.ThrowIfCancellationRequested();

                // Assemble: 300 ms leading silence + clause 1 + exact gapMs silence + clause 2 + 1800 ms trailing silence
                float[] fullPcm = BuildCompositePcm(clause1Pcm, clause2Pcm, leadingSilenceMs: 300, gapMs: gapMs, trailingSilenceMs: 1800);

                var segmenter = new SpeechSegmenter(
                    vad,
                    preRollMs: 300,
                    minSpeechMs: 150,
                    trailingSilenceMs: TrailingSilenceMs)
                {
                    AdaptiveEndpoint = false
                };

                var segments = new List<(float[] Pcm, TimeSpan Start, TimeSpan End)>();
                string? abortReason = null;
                segmenter.UtteranceFinalized += (pcm, start, end) => segments.Add((pcm, start, end));
                segmenter.SegmentAborted += reason => abortReason = reason;

                var vadSw = Stopwatch.StartNew();
                var cursor = TimeSpan.Zero;
                for (int offset = 0; offset < fullPcm.Length; offset += RealisticFrameSamples)
                {
                    int take = Math.Min(RealisticFrameSamples, fullPcm.Length - offset);
                    segmenter.Push16kMono(fullPcm.AsSpan(offset, take), cursor);
                    cursor += TimeSpan.FromMilliseconds(take / 16.0);
                }
                vadSw.Stop();

                var asrSw = Stopwatch.StartNew();
                var transcripts = new List<SpeechTranscript>(segments.Count);
                foreach (var seg in segments)
                {
                    var tr = await asr.TranscribeAsync(seg.Pcm, vocabularyBias: null, ct);
                    transcripts.Add(tr);
                }
                asrSw.Stop();

                string combinedRaw = string.Join(" | ", transcripts.Select(t => t.RawText));
                string combinedNorm = LocalIntentParser.Normalize(string.Join(' ', transcripts.Select(t => t.RawText)));

                var allExpected = Clause1Keywords.Concat(Clause2Keywords).ToArray();
                var (inOrderOk, missingKeywords, orderDetail) = CheckKeywordsInOrder(combinedNorm, allExpected);

                double totalSegAudioMs = segments.Sum(s => s.Pcm.Length / 16.0);
                string reportLine =
                    $"[{voiceName} | gap={gapMs}ms] " +
                    $"clauses=({clause1Ms:0}ms + {gapMs}ms + {clause2Ms:0}ms) " +
                    $"segments={segments.Count} segAudio={totalSegAudioMs:0}ms " +
                    $"vad={vadSw.ElapsedMilliseconds}ms asr={asrSw.ElapsedMilliseconds}ms " +
                    $"missing=[{(missingKeywords.Count == 0 ? "none" : string.Join(",", missingKeywords))}] " +
                    $"order={(inOrderOk ? "OK" : orderDetail)} " +
                    $"transcript=\"{combinedRaw}\"";
                Report(reportLine);

                if (abortReason is not null)
                    failures.Add($"[{voiceName} | gap={gapMs}ms] Segment aborted: {abortReason}");
                if (segments.Count != 1)
                    failures.Add($"[{voiceName} | gap={gapMs}ms] Expected 1 merged segment (trailingSilenceMs={TrailingSilenceMs}), got {segments.Count}. Transcript: \"{combinedRaw}\"");
                if (missingKeywords.Count > 0)
                    failures.Add($"[{voiceName} | gap={gapMs}ms] Missing keywords: [{string.Join(", ", missingKeywords)}]. Transcript: \"{combinedRaw}\"");
                else if (!inOrderOk)
                    failures.Add($"[{voiceName} | gap={gapMs}ms] Keyword order mismatch ({orderDetail}). Transcript: \"{combinedRaw}\"");
            }
        }

        Assert.True(failures.Count == 0, "Speech replay benchmark failures:\n" + string.Join("\n", failures));
    }

    private void Report(string message)
    {
        output.WriteLine(message);
        Console.WriteLine(message);
    }

    private static List<string> DiscoverInstalledEnglishVoices()
    {
        using var synth = new SpeechSynthesizer();
        var english = synth.GetInstalledVoices()
            .Where(v => v.Enabled && v.VoiceInfo.Culture.TwoLetterISOLanguageName.Equals("en", StringComparison.OrdinalIgnoreCase))
            .Select(v => v.VoiceInfo.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (english.Count == 0 && synth.Voice is not null)
            english.Add(synth.Voice.Name);

        return english;
    }

    private static float[] SynthesizeClauseToTrimmed16kMono(string voiceName, string text)
    {
        string tmpWav = Path.Combine(Path.GetTempPath(), $"kitecue_sapi_{Guid.NewGuid():N}.wav");
        try
        {
            using (var synth = new SpeechSynthesizer())
            {
                synth.SelectVoice(voiceName);
                synth.Rate = 0;
                synth.Volume = 100;
                synth.SetOutputToWaveFile(tmpWav);
                synth.Speak(text);
                synth.SetOutputToNull();
            }

            float[] pcm16k = ReplayAudioSource.LoadWavAs16kMono(tmpWav);
            return TrimEdgeSilence(pcm16k, thresholdAbs: 0.004f, padMs: 25);
        }
        finally
        {
            try { if (File.Exists(tmpWav)) File.Delete(tmpWav); } catch { }
        }
    }

    /// <summary>
    /// Removes SAPI's built-in leading/trailing WAV padding so inserted inter-clause gaps
    /// reflect true voiced-to-voiced silence durations (350, 750, 1100 ms).
    /// </summary>
    private static float[] TrimEdgeSilence(float[] pcm16k, float thresholdAbs, int padMs)
    {
        int first = -1;
        int last = -1;
        for (int i = 0; i < pcm16k.Length; i++)
        {
            if (MathF.Abs(pcm16k[i]) >= thresholdAbs)
            {
                if (first < 0) first = i;
                last = i;
            }
        }
        if (first < 0 || last < first) return pcm16k;

        int pad = padMs * 16;
        int start = Math.Max(0, first - pad);
        int end = Math.Min(pcm16k.Length - 1, last + pad);
        int len = end - start + 1;
        var trimmed = new float[len];
        Array.Copy(pcm16k, start, trimmed, 0, len);
        return trimmed;
    }

    private static float[] BuildCompositePcm(float[] clause1, float[] clause2, int leadingSilenceMs, int gapMs, int trailingSilenceMs)
    {
        int lead = leadingSilenceMs * 16;
        int gap = gapMs * 16;
        int trail = trailingSilenceMs * 16;
        var combined = new float[lead + clause1.Length + gap + clause2.Length + trail];
        Array.Copy(clause1, 0, combined, lead, clause1.Length);
        Array.Copy(clause2, 0, combined, lead + clause1.Length + gap, clause2.Length);
        return combined;
    }

    private static (bool InOrder, List<string> Missing, string Detail) CheckKeywordsInOrder(
        string normalizedTranscript,
        IReadOnlyList<string> expectedKeywords)
    {
        var tokens = normalizedTranscript.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var missing = new List<string>();
        int searchFrom = 0;
        bool inOrder = true;
        string detail = "ok";

        foreach (string kw in expectedKeywords)
        {
            int foundAt = Array.FindIndex(tokens, searchFrom, t => string.Equals(t, kw, StringComparison.OrdinalIgnoreCase));
            if (foundAt >= 0)
            {
                searchFrom = foundAt + 1;
                continue;
            }

            int anywhere = Array.FindIndex(tokens, t => string.Equals(t, kw, StringComparison.OrdinalIgnoreCase));
            if (anywhere < 0)
            {
                missing.Add(kw);
                inOrder = false;
            }
            else
            {
                inOrder = false;
                detail = $"keyword '{kw}' appeared out of order at token {anywhere} (expected >= {searchFrom})";
            }
        }

        return (inOrder && missing.Count == 0, missing, detail);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Kitecue.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate Kitecue repository root containing Kitecue.sln.");
    }
}
