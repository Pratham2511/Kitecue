using System.Speech.Synthesis;
using Kitecue.Core;

namespace Kitecue.Audio;

public sealed class WindowsTtsEngine : ITts
{
    private readonly SpeechSynthesizer _synth;
    private readonly object _gate = new();
    private bool _disposed;

    public WindowsTtsEngine()
    {
        _synth = new SpeechSynthesizer();
        _synth.SetOutputToDefaultAudioDevice();
        ActiveVoice = _synth.Voice?.Name ?? "Default";
    }

    public string ActiveVoice { get; private set; }
    public bool IsSpeaking => !_disposed && _synth.State == SynthesizerState.Speaking;

    public IReadOnlyList<string> ListVoices()
    {
        lock (_gate)
        {
            return _synth.GetInstalledVoices()
                .Where(v => v.Enabled)
                .Select(v => v.VoiceInfo.Name)
                .ToList();
        }
    }

    public void SetVoice(string voiceName)
    {
        lock (_gate)
        {
            _synth.SelectVoice(voiceName);
            ActiveVoice = voiceName;
        }
    }

    public Task SpeakAsync(string text, CancellationToken cancellationToken)
    {
        if (_disposed || string.IsNullOrWhiteSpace(text)) return Task.CompletedTask;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Prompt? prompt = null;
        EventHandler<SpeakCompletedEventArgs>? handler = null;
        CancellationTokenRegistration reg = default;

        handler = (_, e) =>
        {
            if (e.Prompt != prompt) return;
            _synth.SpeakCompleted -= handler;
            reg.Dispose();
            if (e.Cancelled) tcs.TrySetCanceled();
            else if (e.Error is not null) tcs.TrySetException(e.Error);
            else tcs.TrySetResult();
        };

        lock (_gate)
        {
            if (cancellationToken.IsCancellationRequested) return Task.FromCanceled(cancellationToken);
            _synth.SpeakCompleted += handler;
            prompt = _synth.SpeakAsync(text);
        }

        reg = cancellationToken.Register(() =>
        {
            StopImmediately();
            tcs.TrySetCanceled();
        });

        return tcs.Task;
    }

    public void StopImmediately()
    {
        lock (_gate)
        {
            if (_disposed) return;
            try { _synth.SpeakAsyncCancelAll(); } catch { /* ignore */ }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _synth.SpeakAsyncCancelAll(); } catch { }
            _synth.Dispose();
        }
    }
}
