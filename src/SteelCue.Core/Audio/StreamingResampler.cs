namespace SteelCue.Core.Audio;

/// <summary>
/// Потоковый ресэмплер на оконном sinc-фильтре. Сохраняет состояние между блоками,
/// поэтому на стыках буферов WASAPI не появляется щелчков.
/// </summary>
public sealed class StreamingResampler
{
    private const int Phases = 512;
    private const int ZeroCrossings = 16;

    private readonly bool _passthrough;
    private readonly double _step;
    private readonly int _halfTaps;
    private readonly float[] _table = [];
    private float[] _buffer;
    private int _count;
    private double _position;

    public StreamingResampler(int inputRate, int outputRate = SpeechAudio.SampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(inputRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outputRate);

        _passthrough = inputRate == outputRate;
        _step = inputRate / (double)outputRate;
        var cutoff = Math.Min(1.0, outputRate / (double)inputRate) * 0.92;
        _halfTaps = (int)Math.Ceiling(ZeroCrossings / cutoff);
        _buffer = new float[Math.Max(8192, _halfTaps * 4)];

        if (_passthrough)
        {
            return;
        }

        _table = BuildTable(_halfTaps, cutoff);
        _count = _halfTaps;
        _position = _halfTaps;
    }

    public float[] Process(ReadOnlySpan<float> input)
    {
        if (_passthrough)
        {
            return input.ToArray();
        }

        if (input.IsEmpty)
        {
            return [];
        }

        EnsureCapacity(_count + input.Length);
        input.CopyTo(_buffer.AsSpan(_count));
        _count += input.Length;

        var capacity = (int)Math.Ceiling((_count - _position) / _step) + 1;
        var output = new float[Math.Max(capacity, 0)];
        var written = 0;
        var taps = _halfTaps * 2;

        while (_position + _halfTaps < _count && written < output.Length)
        {
            var index = (int)Math.Floor(_position);
            var phase = (int)((_position - index) * Phases);
            var coefficients = _table.AsSpan(phase * taps, taps);
            var samples = _buffer.AsSpan(index - _halfTaps + 1, taps);

            var sum = 0f;
            for (var i = 0; i < taps; i++)
            {
                sum += samples[i] * coefficients[i];
            }

            output[written++] = sum;
            _position += _step;
        }

        var keepFrom = Math.Max(0, (int)Math.Floor(_position) - _halfTaps + 1);
        if (keepFrom > 0)
        {
            var keep = Math.Max(0, _count - keepFrom);
            Array.Copy(_buffer, Math.Min(keepFrom, _count), _buffer, 0, keep);
            _count = keep;
            _position -= keepFrom;
        }

        return written == output.Length ? output : output[..written];
    }

    private void EnsureCapacity(int required)
    {
        if (required > _buffer.Length)
        {
            Array.Resize(ref _buffer, Math.Max(required, _buffer.Length * 2));
        }
    }

    private static float[] BuildTable(int halfTaps, double cutoff)
    {
        var taps = halfTaps * 2;
        var table = new float[Phases * taps];

        for (var phase = 0; phase < Phases; phase++)
        {
            var fraction = phase / (double)Phases;
            var sum = 0.0;
            var row = new double[taps];

            for (var k = 0; k < taps; k++)
            {
                // Отсчёт k соответствует смещению (k - halfTaps + 1) от floor(position).
                var x = k - halfTaps + 1 - fraction;
                var window = Blackman(x / halfTaps);
                row[k] = cutoff * Sinc(cutoff * x) * window;
                sum += row[k];
            }

            for (var k = 0; k < taps; k++)
            {
                table[phase * taps + k] = (float)(row[k] / sum);
            }
        }

        return table;
    }

    private static double Sinc(double x) =>
        Math.Abs(x) < 1e-9 ? 1.0 : Math.Sin(Math.PI * x) / (Math.PI * x);

    private static double Blackman(double x)
    {
        if (Math.Abs(x) >= 1.0)
        {
            return 0.0;
        }

        var t = (x + 1.0) / 2.0;
        return 0.42 - 0.5 * Math.Cos(2 * Math.PI * t) + 0.08 * Math.Cos(4 * Math.PI * t);
    }
}
