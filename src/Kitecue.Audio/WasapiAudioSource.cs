using System.Buffers;
using System.Threading.Channels;
using Kitecue.Core;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Kitecue.Audio;

#pragma warning disable CS0618 // WasapiCapture event-driven shared mode pinned for NAudio 3.4.0 compatibility
public sealed class WasapiAudioSource : IAudioSource
{
    private readonly IClock _clock;
    private readonly MMDeviceEnumerator _enumerator;
    private readonly MMDeviceNotificationClient _notifications;
    private readonly Channel<CapturedChunk> _queue;
    private readonly object _stateLock = new();

    private WasapiCapture? _capture;
    private CancellationTokenSource? _pumpCts;
    private Task? _pumpTask;
    private string? _pinnedDeviceId;
    private int _droppedFrames;
    private bool _disposed;

    private readonly record struct CapturedChunk(float[] Buffer, int SampleCount, int SourceRate, int Channels, TimeSpan EnqueuedAt);

    public WasapiAudioSource(IClock clock, int maxQueuedChunks = 64)
    {
        _clock = clock;
        _enumerator = new MMDeviceEnumerator();
        _notifications = _enumerator.CreateNotificationClient();
        _notifications.DeviceStateChanged += OnDeviceStateChanged;
        _notifications.DeviceRemoved += OnDeviceRemoved;
        _notifications.DefaultDeviceChanged += OnDefaultDeviceChanged;
        _queue = Channel.CreateBounded<CapturedChunk>(new BoundedChannelOptions(maxQueuedChunks)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = false
        });
    }

    public AudioDeviceInfo? ActiveDevice { get; private set; }
    public bool IsCapturing { get; private set; }

    public event Action<ReadOnlyMemory<float>, int, TimeSpan>? Pcm16kMonoReady;
    public event Action<AudioMetrics>? MetricsUpdated;
    public event Action<string>? DeviceLost;

    public static IReadOnlyList<AudioDeviceInfo> EnumerateCaptureDevices()
    {
        using var enumerator = new MMDeviceEnumerator();
        string? defaultId = null;
        try
        {
            using var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            defaultId = def?.ID;
        }
        catch
        {
            try
            {
                using var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
                defaultId = def?.ID;
            }
            catch { /* no default capture device */ }
        }

        var list = new List<AudioDeviceInfo>();
        foreach (var dev in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            try
            {
                using (dev)
                {
                    var fmt = dev.AudioClient.MixFormat;
                    list.Add(new AudioDeviceInfo(
                        dev.ID,
                        dev.FriendlyName,
                        string.Equals(dev.ID, defaultId, StringComparison.OrdinalIgnoreCase),
                        fmt.SampleRate,
                        fmt.Channels,
                        fmt.BitsPerSample));
                }
            }
            catch
            {
                // Skip inaccessible endpoint
            }
        }
        return list;
    }

    public Task StartAsync(string? deviceId, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_stateLock)
        {
            StopUnlocked();
            MMDevice? target = null;
            if (!string.IsNullOrWhiteSpace(deviceId))
            {
                try
                {
                    target = _enumerator.GetDevice(deviceId);
                    if (target.DataFlow != DataFlow.Capture || target.State != DeviceState.Active)
                    {
                        target.Dispose();
                        throw new InvalidOperationException("Selected audio endpoint is not an active capture microphone.");
                    }
                    _pinnedDeviceId = target.ID;
                }
                catch (Exception ex) when (ex is not InvalidOperationException)
                {
                    throw new InvalidOperationException($"Microphone endpoint '{deviceId}' is unavailable: {ex.Message}", ex);
                }
            }
            else
            {
                target = _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
                _pinnedDeviceId = null;
            }

            if (target.DataFlow != DataFlow.Capture)
            {
                target.Dispose();
                throw new InvalidOperationException("System playback devices cannot be used as the command microphone.");
            }

            // Event-driven WASAPI shared mode (useEventSync = true, 20 ms buffer)
            var cap = new WasapiCapture(target, useEventSync: true, audioBufferMillisecondsLength: 20);
            var fmt = cap.WaveFormat;
            ActiveDevice = new AudioDeviceInfo(
                target.ID,
                target.FriendlyName,
                _pinnedDeviceId is null,
                fmt.SampleRate,
                fmt.Channels,
                fmt.BitsPerSample);

            _droppedFrames = 0;
            _pumpCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var token = _pumpCts.Token;
            _pumpTask = Task.Run(() => PumpLoopAsync(token));

            cap.DataAvailable += OnDataAvailable;
            cap.RecordingStopped += OnRecordingStopped;
            _capture = cap;
            IsCapturing = true;
            cap.StartRecording();
        }
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        lock (_stateLock)
        {
            StopUnlocked();
        }
        return Task.CompletedTask;
    }

    private void StopUnlocked()
    {
        IsCapturing = false;
        if (_capture is not null)
        {
            try { _capture.DataAvailable -= OnDataAvailable; } catch { }
            try { _capture.RecordingStopped -= OnRecordingStopped; } catch { }
            try { _capture.StopRecording(); } catch { }
            try { _capture.Dispose(); } catch { }
            _capture = null;
        }
        if (_pumpCts is not null)
        {
            try { _pumpCts.Cancel(); } catch { }
            _pumpCts.Dispose();
            _pumpCts = null;
        }
        // Drain queued pooled buffers
        while (_queue.Reader.TryRead(out var leftover))
        {
            ArrayPool<float>.Shared.Return(leftover.Buffer);
        }
    }

    /// <summary>
    /// Audio callback: ONLY copies samples into pooled buffer and enqueues without blocking.
    /// </summary>
    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (!IsCapturing || e.BytesRecorded <= 0 || _capture is null) return;
        var fmt = _capture.WaveFormat;
        var now = _clock.MonotonicNow;

        int bytesPerSample = Math.Max(1, fmt.BitsPerSample / 8);
        int totalSamples = e.BytesRecorded / bytesPerSample;
        if (totalSamples <= 0) return;

        float[] rented = ArrayPool<float>.Shared.Rent(totalSamples);
        int count = 0;
        if (fmt.BitsPerSample == 32 && (fmt.Encoding == WaveFormatEncoding.IeeeFloat ||
            fmt is WaveFormatExtensible ext && ext.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71")))
        {
            for (int offset = 0; offset + 3 < e.BytesRecorded; offset += 4)
            {
                rented[count++] = BitConverter.ToSingle(e.Buffer, offset);
            }
        }
        else if (fmt.BitsPerSample == 16)
        {
            for (int offset = 0; offset + 1 < e.BytesRecorded; offset += 2)
            {
                rented[count++] = BitConverter.ToInt16(e.Buffer, offset) / 32768f;
            }
        }
        else if (fmt.BitsPerSample == 24)
        {
            for (int offset = 0; offset + 2 < e.BytesRecorded; offset += 3)
            {
                int val = (e.Buffer[offset] | (e.Buffer[offset + 1] << 8) | (e.Buffer[offset + 2] << 16));
                if ((val & 0x800000) != 0) val |= unchecked((int)0xFF000000);
                rented[count++] = val / 8388608f;
            }
        }
        else if (fmt.BitsPerSample == 32)
        {
            for (int offset = 0; offset + 3 < e.BytesRecorded; offset += 4)
            {
                rented[count++] = BitConverter.ToInt32(e.Buffer, offset) / 2147483648f;
            }
        }

        if (!_queue.Writer.TryWrite(new CapturedChunk(rented, count, fmt.SampleRate, fmt.Channels, now)))
        {
            ArrayPool<float>.Shared.Return(rented);
            Interlocked.Increment(ref _droppedFrames);
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is not null && IsCapturing)
        {
            IsCapturing = false;
            DeviceLost?.Invoke($"Capture stopped unexpectedly: {e.Exception.Message}");
        }
    }

    private async Task PumpLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var chunk in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    double queueAgeMs = (_clock.MonotonicNow - chunk.EnqueuedAt).TotalMilliseconds;
                    var monoSrc = DownmixToMono(chunk.Buffer.AsSpan(0, chunk.SampleCount), chunk.Channels,
                        out double rmsDb, out double peak, out int clipped);
                    var pcm16k = ResampleLinear(monoSrc, chunk.SourceRate, 16000);

                    var metrics = new AudioMetrics(
                        RmsDb: rmsDb,
                        PeakLinear: peak,
                        ClippedSamples: clipped,
                        DroppedFrames: Volatile.Read(ref _droppedFrames),
                        QueueAgeMs: Math.Max(0, queueAgeMs),
                        IsSilent: rmsDb < -55.0,
                        IsClipping: clipped > 0 || peak >= 0.99,
                        IsLowVolume: rmsDb >= -55.0 && rmsDb < -38.0);

                    MetricsUpdated?.Invoke(metrics);
                    if (pcm16k.Length > 0)
                    {
                        Pcm16kMonoReady?.Invoke(pcm16k, 16000, chunk.EnqueuedAt);
                    }
                }
                finally
                {
                    ArrayPool<float>.Shared.Return(chunk.Buffer);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal stop
        }
    }

    public static float[] DownmixToMono(ReadOnlySpan<float> interleaved, int channels, out double rmsDb, out double peak, out int clipped)
    {
        channels = Math.Max(1, channels);
        int frames = interleaved.Length / channels;
        var mono = new float[frames];
        double sumSq = 0;
        peak = 0;
        clipped = 0;

        for (int i = 0; i < frames; i++)
        {
            float acc = 0;
            for (int c = 0; c < channels; c++)
            {
                float s = interleaved[i * channels + c];
                float abs = MathF.Abs(s);
                if (abs > peak) peak = abs;
                if (abs >= 0.999f) clipped++;
                acc += s;
            }
            float m = acc / channels;
            mono[i] = m;
            sumSq += m * m;
        }

        double rms = frames > 0 ? Math.Sqrt(sumSq / frames) : 0.0;
        rmsDb = rms > 1e-6 ? 20.0 * Math.Log10(rms) : -96.0;
        return mono;
    }

    public static float[] ResampleLinear(ReadOnlySpan<float> input, int srcRate, int dstRate)
    {
        if (input.IsEmpty) return Array.Empty<float>();
        if (srcRate == dstRate) return input.ToArray();

        double ratio = (double)srcRate / dstRate;
        int outLen = Math.Max(1, (int)Math.Round(input.Length / ratio));
        var output = new float[outLen];
        for (int i = 0; i < outLen; i++)
        {
            double pos = i * ratio;
            int idx = (int)pos;
            double frac = pos - idx;
            float s0 = input[Math.Min(idx, input.Length - 1)];
            float s1 = input[Math.Min(idx + 1, input.Length - 1)];
            output[i] = (float)(s0 + (s1 - s0) * frac);
        }
        return output;
    }

    private void OnDeviceStateChanged(object? sender, DeviceStateChangedEventArgs e)
    {
        if (IsCapturing && _pinnedDeviceId is not null &&
            string.Equals(e.DeviceId, _pinnedDeviceId, StringComparison.OrdinalIgnoreCase) &&
            e.NewState != DeviceState.Active)
        {
            _ = StopAsync();
            DeviceLost?.Invoke($"Pinned microphone disconnected or became {e.NewState}. Paused until you choose another device.");
        }
    }

    private void OnDeviceRemoved(object? sender, DeviceNotificationEventArgs e)
    {
        if (IsCapturing && ActiveDevice is not null &&
            string.Equals(e.DeviceId, ActiveDevice.DeviceId, StringComparison.OrdinalIgnoreCase))
        {
            _ = StopAsync();
            DeviceLost?.Invoke("Active microphone was removed. Paused capture.");
        }
    }

    private void OnDefaultDeviceChanged(object? sender, DefaultDeviceChangedEventArgs e)
    {
        if (e.Flow == DataFlow.Capture && IsCapturing && _pinnedDeviceId is null)
        {
            DeviceLost?.Invoke("Default capture device changed; re-open mic to bind the new default.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopAsync().ConfigureAwait(false);
        if (_pumpTask != null) await _pumpTask.ConfigureAwait(false);
        try
        {
            _notifications.DeviceStateChanged -= OnDeviceStateChanged;
            _notifications.DeviceRemoved -= OnDeviceRemoved;
            _notifications.DefaultDeviceChanged -= OnDefaultDeviceChanged;
            _notifications.Dispose();
        }
        catch { }
        _enumerator.Dispose();
    }
}
#pragma warning restore CS0618
