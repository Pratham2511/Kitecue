using System.IO;
using System.Threading.Channels;
using Kitecue.Audio;
using Kitecue.Core;

namespace Kitecue.App;

// The mic, VAD, recognizer and desktop executor never wait on one another's work queues.
// Only commits wait for pending speech, so a correction can preempt the next action.
internal sealed class ContinuousVoiceSession
{
    private readonly object _gate = new();
    private int _pending;
    private TaskCompletionSource? _quiet;
    private void Onset()
    {
        lock (_gate)
            if (_pending++ == 0) _quiet = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private void Settled()
    {
        lock (_gate)
            if (_pending > 0 && --_pending == 0) _quiet?.TrySetResult();
    }
    public async Task WaitForSpeechAsync(CancellationToken ct)
    {
        while (true)
        {
            Task pending;
            lock (_gate)
            {
                if (_pending == 0) return;
                pending = _quiet!.Task;
            }
            await pending.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task RunAsync(IAudioSource input, KitecueSettings settings,
        Action<string> status, Action<double> level, Func<string,Task> deliver, CancellationToken ct)
    {
        string folder = Path.Combine(AppContext.BaseDirectory, "assets", "models");
        var entry = WhisperModelCatalog.All.FirstOrDefault(m => m.FileName == settings.SelectedAsrModel) ?? WhisperModelCatalog.BaseEnQ5;
        var files = new WhisperModelManager(folder);
        if (!files.IsModelInstalledAndValid(entry)) throw new InvalidOperationException("Restore the selected speech model in Settings.");
        using var vad = new SileroVadEngine(Path.Combine(folder, "silero_vad.onnx"));
        await using var asr = new WhisperAsrEngine(files.GetModelPath(entry), new SystemClock(),
            settings.WhisperBackend == "VulkanThenCpu" ? WhisperBackendPreference.VulkanThenCpu : WhisperBackendPreference.Cpu,
            settings.Language) { ShortCommands = true };
        using var life = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = life.Token;
        // Full queues drop oldest audio rather than terminating the active voice session.
        var frames = Channel.CreateBounded<(float[] Pcm, TimeSpan Time)>(
            new BoundedChannelOptions(128) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        var phrases = Channel.CreateBounded<(float[] Audio, long Revision, bool Preview)>(
            new BoundedChannelOptions(8) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true },
            dropped => { if (!dropped.Preview) Settled(); });
        var segmenter = new SpeechSegmenter(
            vad,
            preRollMs: 384,
            minSpeechMs: 160,
            trailingSilenceMs: Math.Clamp(settings.SpeechPauseMs, 900, 2200),
            maxUtteranceMs: 60000,
            minVoicedRms: 0.008f);
        segmenter.QuietPreview += (pcm,revision) =>
        {
            // Optional. Never block a final transcript behind a queue of drafts.
            if (phrases.Reader.Count == 0 && pcm.Length <= 16000 * 8)
                phrases.Writer.TryWrite((pcm,revision,true));
        };
        segmenter.VoiceOnsetDetected += _ => { Onset(); status("Hearing you"); };
        segmenter.NoiseDiscarded += () => { Settled(); status("Listening"); };
        segmenter.SegmentAborted += _ =>
        {
            // Drop overly long recording without killing the voice session.
            Settled();
            status("Long audio dropped · Listening");
        };
        segmenter.UtteranceFinalized += (pcm, _, _) =>
        {
            if (phrases.Writer.TryWrite((pcm, segmenter.VoiceRevision, false)))
                status("Transcribing");
            else
            {
                Settled();
                status("Listening");
            }
        };
        long last = 0;
        void Meter(AudioMetrics m)
        {
            // Transient dropped frames should drop audio silently, not end the session.
            var now = Environment.TickCount64;
            if (now - last < 40) return;
            last = now;
            level(m.RmsDb);
        }
        void Feed(ReadOnlyMemory<float> pcm, int rate, TimeSpan t)
        {
            frames.Writer.TryWrite((pcm.ToArray(), t));
        }
        void Lost(string detail) => frames.Writer.TryComplete(new IOException(detail));

        async Task Detect()
        {
            await foreach (var frame in frames.Reader.ReadAllAsync(token))
            {
                token.ThrowIfCancellationRequested();
                segmenter.Push16kMono(frame.Pcm,frame.Time);
            }
        }
        async Task Decode()
        {
            SpeechTranscript? draft = null;
            long revision = -1;
            await foreach (var part in phrases.Reader.ReadAllAsync(token))
            {
                token.ThrowIfCancellationRequested();
                if (part.Preview)
                {
                    draft = await asr.TranscribeAsync(part.Audio, null, token).ConfigureAwait(false);
                    revision = part.Revision;
                    continue; // Draft text must never reach the planner or input controller.
                }
                var result = revision == part.Revision && draft is not null && !string.IsNullOrWhiteSpace(draft.NormalizedText)
                    ? draft : await asr.TranscribeAsync(part.Audio, null, token).ConfigureAwait(false);
                draft = null;
                token.ThrowIfCancellationRequested();
                string? cleaned = SpeechTranscriptFilter.CleanAndFilter(result.RawText, result.Confidence);
                if (!string.IsNullOrWhiteSpace(cleaned))
                {
                    try
                    {
                        await deliver(cleaned).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch
                    {
                        // A failed task or command dispatch must never terminate the voice session.
                    }
                }
                else status("Listening");
                Settled();
                lock (_gate)
                    if (_pending == 0 && !token.IsCancellationRequested) status("Listening");
            }
        }
        input.DeviceLost += Lost;
        input.Pcm16kMonoReady += Feed;
        input.MetricsUpdated += Meter;
        try
        {
            token.ThrowIfCancellationRequested();
            await input.StartAsync(settings.SelectedMicDeviceId, token).ConfigureAwait(false);
            status("Listening");
            var detection = Task.Run(Detect,token);
            var decoding = Task.Run(Decode,token);
            var first = await Task.WhenAny(detection,decoding).ConfigureAwait(false);
            if (first.IsFaulted)
            {
                lock (_gate) _quiet?.TrySetCanceled();
            }
            await life.CancelAsync();
            await Task.WhenAll(detection,decoding).ConfigureAwait(false);
        }
        finally
        {
            input.DeviceLost -= Lost;
            input.Pcm16kMonoReady -= Feed;
            input.MetricsUpdated -= Meter;
            await input.StopAsync().ConfigureAwait(false);
            lock (_gate) { _pending = 0; _quiet?.TrySetResult(); }
        }
    }
}
