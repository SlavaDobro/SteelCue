namespace SteelCue.Core.Audio;

public sealed record SegmenterOptions
{
    /// <summary>Пауза, после которой реплика считается законченной.</summary>
    public int EndSilenceMs { get; init; } = 700;

    public int MinSpeechMs { get; init; } = 250;

    /// <summary>Длинная речь режется на куски, чтобы расшифровка появлялась без большой задержки.</summary>
    public int MaxUtteranceMs { get; init; } = 18_000;

    public int PreRollMs { get; init; } = 300;

    public int InterimIntervalMs { get; init; } = 1_200;

    /// <summary>Минимальный RMS, ниже которого сигнал никогда не считается речью.</summary>
    public float MinThreshold { get; init; } = 0.006f;
}

/// <summary>Фрагмент речи. Промежуточный — снимок растущей реплики, финальный — законченная реплика.</summary>
public sealed record SpeechSegment(
    long UtteranceId,
    float[] Samples,
    long StartSample,
    long EndSample,
    bool IsFinal,
    bool ContinuesPrevious);

/// <summary>
/// Детектор речи по энергии с адаптивным порогом шума и гистерезисом.
/// Не потокобезопасен: вызывается из одного потока конвейера.
/// </summary>
public sealed class SpeechSegmenter
{
    public const int FrameSamples = SpeechAudio.SampleRate * 30 / 1000;

    private const int FrameMs = 30;
    private const int StartFrames = 3;
    private const int TrailingKeepFrames = 7;
    private const int CutSearchFrames = 50;
    private const float StartNoiseRatio = 3.0f;
    private const float ContinueNoiseRatio = 2.0f;

    private readonly float _minThreshold;
    private readonly int _endSilenceFrames;
    private readonly int _minSpeechFrames;
    private readonly int _maxFrames;
    private readonly int _preRollFrames;
    private readonly int _interimFrames;

    private readonly float[] _frame = new float[FrameSamples];
    private readonly Queue<float[]> _preRoll = new();
    private readonly List<float[]> _frames = [];
    private readonly List<float> _levels = [];

    private int _frameFill;
    private long _processedSamples;
    private long _utteranceStartSample;
    private long _nextUtteranceId = 1;
    private float _noiseFloor = 0.002f;
    private bool _inSpeech;
    private bool _continuesPrevious;
    private int _startRun;
    private int _silenceRun;
    private int _voicedFrames;
    private int _framesSinceInterim;

    public SpeechSegmenter(SegmenterOptions? options = null)
    {
        options ??= new SegmenterOptions();
        _minThreshold = options.MinThreshold;
        _endSilenceFrames = Math.Max(1, options.EndSilenceMs / FrameMs);
        _minSpeechFrames = Math.Max(1, options.MinSpeechMs / FrameMs);
        _maxFrames = Math.Max(CutSearchFrames + 1, options.MaxUtteranceMs / FrameMs);
        _preRollFrames = Math.Max(StartFrames, options.PreRollMs / FrameMs);
        _interimFrames = Math.Max(1, options.InterimIntervalMs / FrameMs);
    }

    public bool IsSpeechActive => _inSpeech;

    public long ProcessedSamples => _processedSamples + _frameFill;

    public void Process(ReadOnlySpan<float> samples, Action<SpeechSegment> sink)
    {
        while (!samples.IsEmpty)
        {
            var take = Math.Min(samples.Length, FrameSamples - _frameFill);
            samples[..take].CopyTo(_frame.AsSpan(_frameFill));
            _frameFill += take;
            samples = samples[take..];

            if (_frameFill == FrameSamples)
            {
                _frameFill = 0;
                ProcessFrame(sink);
            }
        }
    }

    /// <summary>Сдвигает время без анализа звука (режим паузы).</summary>
    public void Advance(long samples)
    {
        _processedSamples += samples;
    }

    /// <summary>Немедленно завершает текущую реплику.</summary>
    public void Flush(Action<SpeechSegment> sink)
    {
        if (_inSpeech)
        {
            Finish(sink, trimTrailingSilence: true);
        }
    }

    public void Reset()
    {
        _frameFill = 0;
        _preRoll.Clear();
        ClearUtterance();
    }

    private void ProcessFrame(Action<SpeechSegment> sink)
    {
        var frame = (float[])_frame.Clone();
        var level = Rms(frame);
        _processedSamples += FrameSamples;

        if (!_inSpeech)
        {
            ProcessIdleFrame(frame, level);
            return;
        }

        _frames.Add(frame);
        _levels.Add(level);
        _framesSinceInterim++;

        if (level >= Math.Max(_minThreshold * 0.6f, _noiseFloor * ContinueNoiseRatio))
        {
            _voicedFrames++;
            _silenceRun = 0;
        }
        else
        {
            _silenceRun++;
        }

        if (_silenceRun >= _endSilenceFrames)
        {
            Finish(sink, trimTrailingSilence: true);
        }
        else if (_frames.Count >= _maxFrames)
        {
            CutLongUtterance(sink);
        }
        else if (_framesSinceInterim >= _interimFrames && _voicedFrames >= _minSpeechFrames)
        {
            _framesSinceInterim = 0;
            sink(BuildSegment(_frames.Count, isFinal: false));
        }
    }

    private void ProcessIdleFrame(float[] frame, float level)
    {
        _preRoll.Enqueue(frame);
        while (_preRoll.Count > _preRollFrames)
        {
            _preRoll.Dequeue();
        }

        if (level >= Math.Max(_minThreshold, _noiseFloor * StartNoiseRatio))
        {
            if (++_startRun >= StartFrames)
            {
                BeginUtterance();
            }

            return;
        }

        _startRun = 0;
        var rate = level < _noiseFloor ? 0.1f : 0.01f;
        _noiseFloor = Math.Clamp(_noiseFloor + (level - _noiseFloor) * rate, 1e-5f, 0.05f);
    }

    private void BeginUtterance()
    {
        foreach (var buffered in _preRoll)
        {
            _frames.Add(buffered);
            _levels.Add(Rms(buffered));
        }

        _utteranceStartSample = _processedSamples - _frames.Count * (long)FrameSamples;
        _preRoll.Clear();
        _inSpeech = true;
        _voicedFrames = _startRun;
        _startRun = 0;
        _silenceRun = 0;
        _framesSinceInterim = 0;
    }

    private void Finish(Action<SpeechSegment> sink, bool trimTrailingSilence)
    {
        var count = _frames.Count;
        if (trimTrailingSilence && _silenceRun > TrailingKeepFrames)
        {
            count -= _silenceRun - TrailingKeepFrames;
        }

        if (_voicedFrames >= _minSpeechFrames && count > 0)
        {
            sink(BuildSegment(count, isFinal: true));
            _nextUtteranceId++;
        }

        ClearUtterance();
    }

    private void CutLongUtterance(Action<SpeechSegment> sink)
    {
        // Режем в самом тихом месте последних полутора секунд, чтобы не разорвать слово.
        var searchFrom = Math.Max(1, _frames.Count - CutSearchFrames);
        var cut = _frames.Count;
        var quietest = float.MaxValue;
        for (var i = searchFrom; i < _frames.Count; i++)
        {
            if (_levels[i] < quietest)
            {
                quietest = _levels[i];
                cut = i + 1;
            }
        }

        sink(BuildSegment(cut, isFinal: true));
        _nextUtteranceId++;

        var cutStart = _utteranceStartSample + cut * (long)FrameSamples;
        _frames.RemoveRange(0, cut);
        _levels.RemoveRange(0, cut);
        _utteranceStartSample = cutStart;
        _continuesPrevious = true;
        _voicedFrames = _frames.Count;
        _silenceRun = 0;
        _framesSinceInterim = 0;
    }

    private SpeechSegment BuildSegment(int frameCount, bool isFinal)
    {
        var samples = new float[frameCount * FrameSamples];
        for (var i = 0; i < frameCount; i++)
        {
            _frames[i].CopyTo(samples, i * FrameSamples);
        }

        return new SpeechSegment(
            _nextUtteranceId,
            samples,
            _utteranceStartSample,
            _utteranceStartSample + samples.Length,
            isFinal,
            _continuesPrevious);
    }

    private void ClearUtterance()
    {
        _frames.Clear();
        _levels.Clear();
        _inSpeech = false;
        _continuesPrevious = false;
        _startRun = 0;
        _silenceRun = 0;
        _voicedFrames = 0;
        _framesSinceInterim = 0;
    }

    private static float Rms(ReadOnlySpan<float> frame)
    {
        var sum = 0.0;
        foreach (var sample in frame)
        {
            sum += sample * sample;
        }

        return (float)Math.Sqrt(sum / frame.Length);
    }
}
