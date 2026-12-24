using System.IO;
using System.Threading.Channels;
using Kitecue.Audio;
using Kitecue.Core;

namespace Kitecue.App;

internal sealed record VoiceResult(string Text, AudioDeviceInfo? Device, AudioMetrics? Peak);

internal static class VoiceTurn
{
    // A new source and segmenter for each turn keep cancelled audio out of the next turn.
    public static async Task<VoiceResult> ListenAsync(IAudioSource input, KitecueSettings settings,
        IProgress<string> started, IProgress<double> meter, Action decoding, CancellationToken ct, CancellationToken release = default)
    {
        var models = Path.Combine(AppContext.BaseDirectory, "assets", "models");
        var entry = WhisperModelCatalog.All.FirstOrDefault(m => m.FileName == settings.SelectedAsrModel)
            ?? WhisperModelCatalog.BaseEnQ5;
        var files = new WhisperModelManager(models);
        if (!files.IsModelInstalledAndValid(entry))
            throw new InvalidOperationException("Speech model missing or damaged. Choose an installed model in Settings or restore the full app folder.");

        using var vad = new SileroVadEngine(Path.Combine(models, "silero_vad.onnx"));
        var detector = new SpeechSegmenter(vad, minSpeechMs: 160, trailingSilenceMs: release.CanBeCanceled ? 65000 : Math.Clamp(settings.SpeechPauseMs, 900, 2200), maxUtteranceMs: 60000, minVoicedRms: 0.008f);
        float[]? speech = null;
        string? failure = null;
        detector.UtteranceFinalized += (pcm, _, _) => speech ??= pcm;
        detector.SegmentAborted += _ => failure = "That request was too long. Try one shorter sentence.";
        var queue = Channel.CreateBounded<(float[] Samples, TimeSpan Time)>(
            new BoundedChannelOptions(128) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        AudioMetrics? peak = null;
        long last = 0;
        double level = -96;
        void Metrics(AudioMetrics m)
        {
            if (peak == null || m.RmsDb > peak.RmsDb) peak = m;
            long now = Environment.TickCount64;
            bool rising = m.RmsDb > level + 4;
            level = Math.Max(level, m.RmsDb);
            if (!rising && now - last < 45) return;
            last = now;
            meter.Report(level);
            level = Math.Max(-96, level - 5);
        }
        void Feed(ReadOnlyMemory<float> pcm, int rate, TimeSpan time)
        {
            queue.Writer.TryWrite((pcm.ToArray(), time));
        }
        void Lost(string reason) => queue.Writer.TryComplete(new InvalidOperationException(reason));
        input.Pcm16kMonoReady += Feed;
        input.MetricsUpdated += Metrics;
        input.DeviceLost += Lost;
        AudioDeviceInfo? device;
        try
        {
            ct.ThrowIfCancellationRequested();
            await input.StartAsync(settings.SelectedMicDeviceId, ct);
            device = input.ActiveDevice;
            started.Report(device?.FriendlyName ?? "Windows microphone");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var onRelease = release.Register(() => queue.Writer.TryComplete());
            deadline.CancelAfter(TimeSpan.FromSeconds(65));
            try
            {
                await foreach (var frame in queue.Reader.ReadAllAsync(deadline.Token))
                {
                    ct.ThrowIfCancellationRequested();
                    detector.Push16kMono(frame.Samples, frame.Time);
                    if (failure != null) throw new InvalidOperationException(failure);
                    if (speech != null) break;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new InvalidOperationException(peak is null || peak.RmsDb < -55 ?
                    "No microphone signal. Check mute and choose your microphone in Settings." :
                    "I couldn't make out a complete request. Try speaking closer to the mic, then pause.");
            }
        }
        finally
        {
            input.Pcm16kMonoReady -= Feed;
            input.MetricsUpdated -= Metrics;
            input.DeviceLost -= Lost;
            await input.StopAsync();
        }
        ct.ThrowIfCancellationRequested();
        if (release.IsCancellationRequested && speech is null) detector.FlushIfInSpeech(TimeSpan.Zero);
        if (speech is null) throw new InvalidOperationException("No speech detected. Try again.");
        decoding();
        await using var asr = new WhisperAsrEngine(files.GetModelPath(entry), new SystemClock(),
            settings.WhisperBackend == "VulkanThenCpu" ? WhisperBackendPreference.VulkanThenCpu : WhisperBackendPreference.Cpu,
            settings.Language);
        var transcript = await asr.TranscribeAsync(speech, null, ct);
        ct.ThrowIfCancellationRequested();
        string? cleaned = SpeechTranscriptFilter.CleanAndFilter(transcript.RawText, transcript.Confidence);
        if (string.IsNullOrWhiteSpace(cleaned))
            throw new InvalidOperationException("I heard sound but couldn't recognize words. Try again.");
        return new VoiceResult(cleaned, device, peak);
    }
}
