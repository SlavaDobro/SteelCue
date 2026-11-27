using System.Buffers.Binary;
using NAudio.Wave;

namespace SteelCue.Audio;

/// <summary>Преобразует блок WASAPI (float или PCM, любое число каналов) в моно float.</summary>
internal sealed class PcmDecoder
{
    private static readonly Guid FloatSubFormat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid PcmSubFormat = new("00000001-0000-0010-8000-00aa00389b71");

    private readonly bool _isFloat;
    private readonly int _bytesPerSample;
    private readonly int _channels;
    private readonly int _blockAlign;

    public PcmDecoder(WaveFormat format)
    {
        _channels = Math.Max(1, format.Channels);
        _blockAlign = format.BlockAlign;
        _bytesPerSample = format.BlockAlign / _channels;
        _isFloat = ResolveIsFloat(format);

        var supported = _isFloat ? _bytesPerSample is 4 or 8 : _bytesPerSample is 1 or 2 or 3 or 4;
        if (!supported)
        {
            throw new NotSupportedException($"Неподдерживаемый формат звука: {format.Encoding}, {format.BitsPerSample} бит.");
        }
    }

    public float[] DecodeToMono(ReadOnlySpan<byte> data)
    {
        var frames = data.Length / _blockAlign;
        var output = new float[frames];

        for (var frame = 0; frame < frames; frame++)
        {
            var slice = data.Slice(frame * _blockAlign, _blockAlign);
            var sum = 0f;
            for (var channel = 0; channel < _channels; channel++)
            {
                sum += ReadSample(slice.Slice(channel * _bytesPerSample, _bytesPerSample));
            }

            output[frame] = sum / _channels;
        }

        return output;
    }

    private float ReadSample(ReadOnlySpan<byte> bytes)
    {
        if (_isFloat)
        {
            return _bytesPerSample == 4
                ? BinaryPrimitives.ReadSingleLittleEndian(bytes)
                : (float)BinaryPrimitives.ReadDoubleLittleEndian(bytes);
        }

        return _bytesPerSample switch
        {
            1 => (bytes[0] - 128) / 128f,
            2 => BinaryPrimitives.ReadInt16LittleEndian(bytes) / 32768f,
            3 => ((bytes[2] << 24 | bytes[1] << 16 | bytes[0] << 8) >> 8) / 8388608f,
            _ => BinaryPrimitives.ReadInt32LittleEndian(bytes) / 2147483648f,
        };
    }

    private static bool ResolveIsFloat(WaveFormat format)
    {
        if (format is WaveFormatExtensible extensible)
        {
            if (extensible.SubFormat == FloatSubFormat)
            {
                return true;
            }

            if (extensible.SubFormat == PcmSubFormat)
            {
                return false;
            }

            throw new NotSupportedException("Неподдерживаемый подформат звука.");
        }

        return format.Encoding switch
        {
            WaveFormatEncoding.IeeeFloat => true,
            WaveFormatEncoding.Pcm => false,
            _ => throw new NotSupportedException($"Неподдерживаемая кодировка звука: {format.Encoding}."),
        };
    }
}
