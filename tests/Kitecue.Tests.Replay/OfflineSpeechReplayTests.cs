using System.Speech.Synthesis;
using Kitecue.Audio;
using Kitecue.Core;
using Xunit;

namespace Kitecue.Tests.Replay;

public sealed class OfflineSpeechReplayTests
{
    [Fact]
    public async Task SileroVad_And_WhisperBaseEn_RecognizeOfflineSliceCommands()
    {
        string repoRoot = FindRepoRoot();
        string sileroPath = Path.Combine(repoRoot, "assets", "models", "silero_vad.onnx");
        string whisperPath = Path.Combine(repoRoot, ".build", "models", "ggml-base.en-q5_1.bin");

        Assert.True(File.Exists(sileroPath), $"Missing {sileroPath}");
        Assert.True(File.Exists(whisperPath), $"Missing {whisperPath}");

        var clock = new FakeClock();
        using var vad = new SileroVadEngine(sileroPath);
        var meta = vad.DescribeMetadata();
        Assert.NotEmpty(meta);

        await using var asr = new WhisperAsrEngine(whisperPath, clock, WhisperBackendPreference.Cpu, "en");
        await using var replay = new ReplayAudioSource(clock);
        await replay.StartAsync("test-replay", TestContext.Current.CancellationToken);

        var segmenter = new SpeechSegmenter(vad);
        var segments = new List<float[]>();
        segmenter.UtteranceFinalized += (pcm, _, _) => segments.Add(pcm);
        replay.Pcm16kMonoReady += (mem, _, ts) => segmenter.Push16kMono(mem.Span, ts);

        var tmpDir = Path.Combine(Path.GetTempPath(), "kitecue_replay_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            var cases = new (string Phrase, IntentKind Expected)[]
            {
                ("Show the blue button", IntentKind.Point),
                ("Click it", IntentKind.Invoke),
                ("Type hello", IntentKind.Dictation),
                ("Stop", IntentKind.Stop),
                ("Can you hear me?", IntentKind.LocalDiagnostic)
            };

            foreach (var (phrase, expected) in cases)
            {
                string wav = Path.Combine(tmpDir, $"{expected}.wav");
                using (var synth = new SpeechSynthesizer())
                {
                    synth.SetOutputToWaveFile(wav);
                    synth.Rate = 0;
                    synth.Speak(phrase);
                    synth.SetOutputToNull();
                }

                segments.Clear();
                segmenter.Reset();
                var pcm16 = ReplayAudioSource.LoadWavAs16kMono(wav);
                replay.FeedSamples16kMono(pcm16, trailingSilenceMs: 700);
                if (segments.Count == 0) segmenter.FlushIfInSpeech(clock.MonotonicNow);

                Assert.NotEmpty(segments);
                var tr = await asr.TranscribeAsync(segments[0], ["Kdenlive", "Helium", "Pricedown", "GTA", "Jason"], TestContext.Current.CancellationToken);
                var parsed = LocalIntentParser.Parse(tr.RawText);
                Assert.Equal(expected, parsed.Kind);
            }
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Kitecue.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repo root.");
    }
}
