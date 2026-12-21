using Kitecue.Core;
using NAudio.Wave;

namespace Kitecue.Audio;

/// <summary>
/// Deterministic offline audio source that feeds WAV audio (with optional digital background mix)
/// through the exact same 16 kHz mono resampling & metrics path as live WASAPI capture.
/// </summary>
public sealed class ReplayAudioSource : IAudioSource
{
    private readonly IClock _clock;
    private readonly int _chunkSamples16k;

    public ReplayAudioSource(IClock clock, int chunkSamples16k = 512)
    {
        _clock = clock;
        _chunkSamples16k = chunkSamples16k;
    }

    public AudioDeviceInfo? ActiveDevice { get; private set; }
    public bool IsCapturing { get; private set; }

    public event Action<ReadOnlyMemory<float>, int, TimeSpan>? Pcm16kMonoReady;
    public event Action<AudioMetrics>? MetricsUpdated;
    public event Action<string>? DeviceLost;

    public Task StartAsync(string? deviceId, CancellationToken cancellationToken)
    {
        ActiveDevice = new AudioDeviceInfo(deviceId ?? "replay-wav", "Offline WAV Replay", true, 16000, 1, 32);
        IsCapturing = true;
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        IsCapturing = false;
        return Task.CompletedTask;
    }

    public static float[] LoadWavAs16kMono(string wavPath)
    {
        using var reader = new AudioFileReader(wavPath);
        ISampleProvider sampleProvider = reader;
        var fmt = sampleProvider.WaveFormat;
        var all = new List<float>();
        var buf = new float[fmt.SampleRate * fmt.Channels];
        int read;
        while ((read = sampleProvider.Read(buf.AsSpan())) > 0)
        {
            for (int i = 0; i < read; i++) all.Add(buf[i]);
        }

        var mono = WasapiAudioSource.DownmixToMono(all.ToArray(), fmt.Channels, out _, out _, out _);
        return WasapiAudioSource.ResampleLinear(mono, fmt.SampleRate, 16000);
    }

    public static float[] MixWithBackgroundDb(ReadOnlySpan<float> foreground, ReadOnlySpan<float> background, double backgroundGainDb)
    {
        float gain = (float)Math.Pow(10.0, backgroundGainDb / 20.0);
        var mixed = new float[foreground.Length];
        for (int i = 0; i < foreground.Length; i++)
        {
            float bg = background.Length > 0 ? background[i % background.Length] * gain : 0f;
            mixed[i] = Math.Clamp(foreground[i] + bg, -1f, 1f);
        }
        return mixed;
    }

    public void FeedSamples16kMono(ReadOnlySpan<float> samples, int trailingSilenceMs = 600)
    {
        int silenceSamples = trailingSilenceMs * 16;
        var padded = new float[samples.Length + silenceSamples];
        samples.CopyTo(padded);

        var t = _clock.MonotonicNow;
        int offset = 0;
        while (offset < padded.Length)
        {
            int take = Math.Min(_chunkSamples16k, padded.Length - offset);
            var slice = padded.AsMemory(offset, take);
            WasapiAudioSource.DownmixToMono(slice.Span, 1, out double rmsDb, out double peak, out int clipped);
            MetricsUpdated?.Invoke(new AudioMetrics(
                rmsDb, peak, clipped, 0, 0.5, rmsDb < -55, clipped > 0, rmsDb >= -55 && rmsDb < -38));
            Pcm16kMonoReady?.Invoke(slice, 16000, t);
            offset += take;
            t += TimeSpan.FromMilliseconds(take / 16.0);
        }
    }

    public void SimulateDeviceLoss(string message) => DeviceLost?.Invoke(message);

    public ValueTask DisposeAsync()
    {
        IsCapturing = false;
        return ValueTask.CompletedTask;
    }
}
