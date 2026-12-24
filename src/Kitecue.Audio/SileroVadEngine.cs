using Kitecue.Core;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Kitecue.Audio;

/// <summary>
/// Silero VAD v5 ONNX runner on CPU. Inspects InputMetadata dynamically so exact tensor names
/// and shapes are verified from the pinned model file.
/// </summary>
public sealed class SileroVadEngine : IVad
{
    private readonly InferenceSession _session;
    private readonly bool _isV5State;
    private readonly string _inputName;
    private readonly string _srName;
    private readonly string _stateName;
    private readonly string? _cStateName;
    private readonly string _probOutName;
    private readonly string _stateOutName;
    private readonly string? _cOutName;
    private readonly int[] _stateShape;
    private readonly int _contextSize = 64; // Silero v5 prepends 64 context samples at 16 kHz

    private float[] _state;
    private float[]? _cState;
    private float[] _context;
    private bool _disposed;

    public SileroVadEngine(string onnxModelPath)
    {
        if (!File.Exists(onnxModelPath))
            throw new FileNotFoundException("Silero VAD ONNX model not found.", onnxModelPath);

        var opts = new SessionOptions
        {
            InterOpNumThreads = 1,
            IntraOpNumThreads = 1,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
        };
        _session = new InferenceSession(onnxModelPath, opts);

        var inputs = _session.InputMetadata;
        var outputs = _session.OutputMetadata;

        _inputName = inputs.Keys.First(k => k.Contains("input", StringComparison.OrdinalIgnoreCase));
        _srName = inputs.Keys.First(k => k.Equals("sr", StringComparison.OrdinalIgnoreCase));

        if (inputs.ContainsKey("state"))
        {
            _isV5State = true;
            _stateName = "state";
            _stateShape = [2, 1, 128];
            _probOutName = outputs.Keys.First(k => k.Contains("output", StringComparison.OrdinalIgnoreCase));
            _stateOutName = outputs.Keys.First(k => k.Contains("state", StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            _isV5State = false;
            _stateName = "h";
            _cStateName = "c";
            _stateShape = [2, 1, 64];
            _probOutName = outputs.Keys.First(k => k.Contains("output", StringComparison.OrdinalIgnoreCase));
            _stateOutName = "hn";
            _cOutName = "cn";
        }

        int stateLen = _stateShape[0] * _stateShape[1] * _stateShape[2];
        _state = new float[stateLen];
        if (!_isV5State) _cState = new float[stateLen];
        _context = new float[_contextSize];
    }

    public int FrameSizeSamples => 512;
    public int SampleRate => 16000;

    public IReadOnlyDictionary<string, string> DescribeMetadata()
    {
        var dict = new Dictionary<string, string>();
        foreach (var kv in _session.InputMetadata)
            dict[$"in:{kv.Key}"] = $"{kv.Value.ElementType} [{string.Join(",", kv.Value.Dimensions)}]";
        foreach (var kv in _session.OutputMetadata)
            dict[$"out:{kv.Key}"] = $"{kv.Value.ElementType} [{string.Join(",", kv.Value.Dimensions)}]";
        return dict;
    }

    public void Reset()
    {
        Array.Clear(_state);
        if (_cState is not null) Array.Clear(_cState);
        Array.Clear(_context);
    }

    public float ProcessFrame(ReadOnlySpan<float> frame16k)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (frame16k.Length != FrameSizeSamples)
            throw new ArgumentException($"Expected {FrameSizeSamples} samples at 16 kHz, got {frame16k.Length}.", nameof(frame16k));

        float[] inputBuf;
        if (_isV5State)
        {
            inputBuf = new float[_contextSize + FrameSizeSamples];
            Array.Copy(_context, 0, inputBuf, 0, _contextSize);
            frame16k.CopyTo(inputBuf.AsSpan(_contextSize));
            frame16k.Slice(FrameSizeSamples - _contextSize, _contextSize).CopyTo(_context);
        }
        else
        {
            inputBuf = frame16k.ToArray();
        }

        var inputTensor = new DenseTensor<float>(inputBuf, [1, inputBuf.Length]);
        var srTensor = new DenseTensor<long>(new long[] { SampleRate }, [1]);
        var stateTensor = new DenseTensor<float>(_state, _stateShape);

        var feeds = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor(_inputName, inputTensor),
            NamedOnnxValue.CreateFromTensor(_stateName, stateTensor),
            NamedOnnxValue.CreateFromTensor(_srName, srTensor)
        };

        if (!_isV5State && _cStateName is not null && _cState is not null)
        {
            feeds.Add(NamedOnnxValue.CreateFromTensor(_cStateName, new DenseTensor<float>(_cState, _stateShape)));
        }

        using var results = _session.Run(feeds);
        float prob = results.First(r => r.Name == _probOutName).AsEnumerable<float>().First();
        var nextState = results.First(r => r.Name == _stateOutName).AsEnumerable<float>().ToArray();
        Array.Copy(nextState, _state, Math.Min(nextState.Length, _state.Length));

        if (!_isV5State && _cOutName is not null && _cState is not null)
        {
            var nextC = results.First(r => r.Name == _cOutName).AsEnumerable<float>().ToArray();
            Array.Copy(nextC, _cState, Math.Min(nextC.Length, _cState.Length));
        }

        return prob;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _session.Dispose();
    }
}

/// <summary>
/// Bounded speech endpointing state machine around IVad:
/// ~300 ms pre-roll, ~150 ms min voiced segment (with short-command support),
/// ~400 ms trailing silence, bounded ring buffer that aborts uncertain utterances on overrun.
/// </summary>
public sealed class SpeechSegmenter
{
    private readonly IVad _vad;
    private readonly int _preRollSamples;
    private readonly int _minSpeechSamples;
    private readonly int _trailingSilenceSamples;
    private readonly int _maxUtteranceSamples;
    private readonly float _speechThreshold;
    private readonly float _minVoicedRms;

    private readonly Queue<float> _preRoll = new();
    private readonly List<float> _accumulator = new();
    private readonly List<float> _pendingRemainder = new();

    private bool _inSpeech;
    private int _voicedSamples;
    private double _voicedEnergySum;
    private int _voicedEnergySamples;
    private int _silenceSamples;
    private TimeSpan _speechStartMono;

    public SpeechSegmenter(
        IVad vad,
        int preRollMs = 300,
        int minSpeechMs = 150,
        int trailingSilenceMs = 420,
        int maxUtteranceMs = 15000,
        float speechThreshold = 0.45f,
        float minVoicedRms = 0f)
    {
        _vad = vad;
        _preRollSamples = preRollMs * 16;
        _minSpeechSamples = minSpeechMs * 16;
        _trailingSilenceSamples = trailingSilenceMs * 16;
        _maxUtteranceSamples = maxUtteranceMs * 16;
        _speechThreshold = speechThreshold;
        _minVoicedRms = Math.Max(0f, minVoicedRms);
    }

    public event Action<TimeSpan>? VoiceOnsetDetected;
    public event Action<float[], TimeSpan, TimeSpan>? UtteranceFinalized;
    public event Action<string>? SegmentAborted;
    public event Action? NoiseDiscarded;
    // Speculation can overlap CPU decoding with the quiet tail. A revision changes on
    // every voiced frame, so a resumed clause always invalidates the draft.
    public event Action<float[],long>? QuietPreview;
    public long VoiceRevision { get; private set; }
    private bool _previewSent;
    public bool AdaptiveEndpoint { get; init; }
    public bool HasSpeech => _inSpeech;

    public void Reset()
    {
        _vad.Reset();
        _preRoll.Clear();
        _accumulator.Clear();
        _pendingRemainder.Clear();
        _previewSent = false;
        _inSpeech = false;
        _voicedSamples = 0;
        _voicedEnergySum = 0;
        _voicedEnergySamples = 0;
        _silenceSamples = 0;
    }

    private void AccumulateVoicedEnergy(ReadOnlySpan<float> frame)
    {
        double sum = 0;
        for (int i = 0; i < frame.Length; i++) sum += (double)frame[i] * frame[i];
        _voicedEnergySum += sum;
        _voicedEnergySamples += frame.Length;
    }

    private bool MeetsVoicedEnergyFloor()
    {
        if (_minVoicedRms <= 0f) return true;
        if (_voicedEnergySamples <= 0) return false;
        double rms = Math.Sqrt(_voicedEnergySum / _voicedEnergySamples);
        return rms >= _minVoicedRms;
    }

    public void Push16kMono(ReadOnlySpan<float> samples, TimeSpan timestampMono)
    {
        foreach (float s in samples) _pendingRemainder.Add(s);

        int frameSize = _vad.FrameSizeSamples;
        int offset = 0;
        var frameBuf = new float[frameSize];

        while (_pendingRemainder.Count - offset >= frameSize)
        {
            _pendingRemainder.CopyTo(offset, frameBuf, 0, frameSize);
            offset += frameSize;

            float prob = _vad.ProcessFrame(frameBuf);
            bool isVoice = prob >= _speechThreshold;
            if (isVoice) VoiceRevision++;

            if (!_inSpeech)
            {
                foreach (float s in frameBuf)
                {
                    _preRoll.Enqueue(s);
                    if (_preRoll.Count > _preRollSamples) _preRoll.Dequeue();
                }

                if (isVoice)
                {
                    _inSpeech = true;
                    _voicedSamples = frameSize;
                    _voicedEnergySum = 0;
                    _voicedEnergySamples = 0;
                    AccumulateVoicedEnergy(frameBuf);
                    _silenceSamples = 0;
                    _speechStartMono = timestampMono;
                    _accumulator.Clear();
                    _accumulator.AddRange(_preRoll); // Includes the triggering frame.
                    VoiceOnsetDetected?.Invoke(timestampMono);
                }
            }
            else
            {
                if (_accumulator.Count + frameSize > _maxUtteranceSamples)
                {
                    // Bounded buffer overrun: abort uncertain turn instead of executing clipped phrase
                    ResetUtteranceStateOnly();
                    SegmentAborted?.Invoke("Utterance exceeded bounded buffer; aborted uncertain turn.");
                    continue;
                }

                _accumulator.AddRange(frameBuf);
                if (isVoice)
                {
                    _voicedSamples += frameSize;
                    AccumulateVoicedEnergy(frameBuf);
                    _silenceSamples = 0;
                }
                else
                {
                    _silenceSamples += frameSize;
                    if (QuietPreview != null && !_previewSent && _silenceSamples >= 9600 &&
                        _voicedSamples >= _minSpeechSamples && MeetsVoicedEnergyFloor() && _trailingSilenceSamples > _silenceSamples)
                    {
                        _previewSent = true;
                        QuietPreview.Invoke(_accumulator.ToArray(), VoiceRevision);
                    }
                    int endpoint = AdaptiveEndpoint ? (_voicedSamples < 6400 ? 6720 :
                        _voicedSamples > 32000 ? 10880 : _trailingSilenceSamples) : _trailingSilenceSamples;
                    if (_silenceSamples >= endpoint)
                    {
                        if (_voicedSamples >= _minSpeechSamples && MeetsVoicedEnergyFloor())
                        {
                            var finalBuf = _accumulator.ToArray();
                            var start = _speechStartMono;
                            ResetUtteranceStateOnly();
                            UtteranceFinalized?.Invoke(finalBuf, start, timestampMono);
                        }
                        else
                        {
                            ResetUtteranceStateOnly();
                            NoiseDiscarded?.Invoke();
                        }
                    }
                }
            }
        }

        if (offset > 0)
        {
            int removeCount = Math.Min(offset, _pendingRemainder.Count);
            if (removeCount > 0) _pendingRemainder.RemoveRange(0, removeCount);
        }
    }

    private void ResetUtteranceStateOnly()
    {
        _vad.Reset();
        _preRoll.Clear();
        _accumulator.Clear();
        _previewSent = false;
        _inSpeech = false;
        _voicedSamples = 0;
        _voicedEnergySum = 0;
        _voicedEnergySamples = 0;
        _silenceSamples = 0;
    }

    public void FlushIfInSpeech(TimeSpan timestampMono)
    {
        if (_inSpeech && _voicedSamples >= _minSpeechSamples && MeetsVoicedEnergyFloor() && _accumulator.Count > 0)
        {
            var finalBuf = _accumulator.ToArray();
            var start = _speechStartMono;
            Reset();
            UtteranceFinalized?.Invoke(finalBuf, start, timestampMono);
        }
        else
        {
            Reset();
        }
    }
}
