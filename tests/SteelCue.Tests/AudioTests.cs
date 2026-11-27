using SteelCue.Core.Audio;

namespace SteelCue.Tests;

public class ResamplerTests
{
    [Theory]
    [InlineData(48000)]
    [InlineData(44100)]
    [InlineData(96000)]
    public void Keeps_speech_frequency_and_duration(int rate)
    {
        var input = Sine(440, rate, seconds: 1);
        var output = ProcessInBlocks(new StreamingResampler(rate), input, 480);

        Assert.InRange(output.Length, 15_900, 16_010);
        var body = output[2000..14000];
        Assert.InRange(EstimateFrequency(body, 16000), 435, 445);
        Assert.InRange(Rms(body), 0.65, 0.76);
    }

    [Fact]
    public void Suppresses_frequencies_above_new_nyquist()
    {
        var input = Sine(12_000, 48000, seconds: 1);
        var output = new StreamingResampler(48000).Process(input);
        Assert.True(Rms(output[2000..14000]) < 0.01, "Частота выше 8 кГц должна подавляться");
    }

    [Fact]
    public void Block_size_does_not_change_result()
    {
        var input = Sine(700, 48000, seconds: 0.5);
        var whole = new StreamingResampler(48000).Process(input);
        var blocks = ProcessInBlocks(new StreamingResampler(48000), input, 137);

        Assert.InRange(blocks.Length, whole.Length - 1, whole.Length + 1);
        for (var i = 0; i < Math.Min(whole.Length, blocks.Length); i++)
        {
            Assert.Equal(whole[i], blocks[i], 3);
        }
    }

    internal static float[] Sine(double frequency, int rate, double seconds, double amplitude = 1)
    {
        var samples = new float[(int)(rate * seconds)];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)(amplitude * Math.Sin(2 * Math.PI * frequency * i / rate));
        }

        return samples;
    }

    private static float[] ProcessInBlocks(StreamingResampler resampler, float[] input, int block)
    {
        var output = new List<float>();
        for (var i = 0; i < input.Length; i += block)
        {
            output.AddRange(resampler.Process(input.AsSpan(i, Math.Min(block, input.Length - i))));
        }

        return [.. output];
    }

    private static double EstimateFrequency(float[] samples, int rate)
    {
        var crossings = 0;
        for (var i = 1; i < samples.Length; i++)
        {
            if (samples[i - 1] < 0 && samples[i] >= 0)
            {
                crossings++;
            }
        }

        return crossings * (double)rate / samples.Length;
    }

    private static double Rms(float[] samples) => Math.Sqrt(samples.Average(s => s * (double)s));
}

public class SegmenterTests
{
    private const int Rate = SpeechAudio.SampleRate;

    [Fact]
    public void Finishes_utterance_after_pause()
    {
        var segments = Run(new SegmenterOptions { EndSilenceMs = 600 }, Silence(0.5), Voice(1.5), Silence(1));
        var final = Assert.Single(segments, s => s.IsFinal);

        Assert.InRange(final.Samples.Length / (double)Rate, 1.5, 2.3);
        Assert.InRange(final.StartSample / (double)Rate, 0.1, 0.55);
    }

    [Fact]
    public void Short_pause_does_not_split_utterance()
    {
        var segments = Run(new SegmenterOptions { EndSilenceMs = 700 }, Voice(1), Silence(0.3), Voice(1), Silence(1));
        Assert.Single(segments, s => s.IsFinal);
    }

    [Fact]
    public void Long_pause_produces_two_utterances_with_distinct_ids()
    {
        var finals = Run(new SegmenterOptions { EndSilenceMs = 500 }, Voice(1), Silence(1), Voice(1), Silence(1))
            .Where(s => s.IsFinal).ToList();

        Assert.Equal(2, finals.Count);
        Assert.NotEqual(finals[0].UtteranceId, finals[1].UtteranceId);
        Assert.True(finals[1].StartSample >= finals[0].EndSample, "Фрагменты не должны перекрываться");
    }

    [Fact]
    public void Ignores_silence_and_clicks()
    {
        var click = Voice(0.06);
        Assert.Empty(Run(new SegmenterOptions(), Silence(1), click, Silence(1)));
    }

    [Fact]
    public void Adapts_to_background_noise()
    {
        var random = new Random(7);
        var noise = new float[Rate * 3];
        for (var i = 0; i < noise.Length; i++)
        {
            noise[i] = (float)((random.NextDouble() - 0.5) * 0.008);
        }

        Assert.Empty(Run(new SegmenterOptions(), noise));
    }

    [Fact]
    public void Long_speech_is_cut_without_losing_or_repeating_audio()
    {
        var options = new SegmenterOptions { MaxUtteranceMs = 5000, EndSilenceMs = 500 };
        var finals = Run(options, Voice(12), Silence(1)).Where(s => s.IsFinal).ToList();

        Assert.True(finals.Count >= 3);
        Assert.False(finals[0].ContinuesPrevious);
        Assert.True(finals[1].ContinuesPrevious);
        for (var i = 1; i < finals.Count; i++)
        {
            Assert.Equal(finals[i - 1].EndSample, finals[i].StartSample);
        }
    }

    [Fact]
    public void Emits_interim_snapshots_of_growing_utterance()
    {
        var segments = Run(new SegmenterOptions { InterimIntervalMs = 500 }, Voice(2.5), Silence(1));
        var interims = segments.Where(s => !s.IsFinal).ToList();

        Assert.True(interims.Count >= 3);
        Assert.True(interims[^1].Samples.Length > interims[0].Samples.Length);
        Assert.All(interims, s => Assert.Equal(segments.Last().UtteranceId, s.UtteranceId));
    }

    [Fact]
    public void Flush_finishes_current_utterance()
    {
        var segmenter = new SpeechSegmenter();
        var result = new List<SpeechSegment>();
        segmenter.Process(Voice(1), result.Add);
        Assert.True(segmenter.IsSpeechActive);

        segmenter.Flush(result.Add);

        Assert.False(segmenter.IsSpeechActive);
        Assert.Single(result, s => s.IsFinal);
    }

    private static List<SpeechSegment> Run(SegmenterOptions options, params float[][] parts)
    {
        var segmenter = new SpeechSegmenter(options);
        var result = new List<SpeechSegment>();
        foreach (var part in parts)
        {
            for (var i = 0; i < part.Length; i += 320)
            {
                segmenter.Process(part.AsSpan(i, Math.Min(320, part.Length - i)), result.Add);
            }
        }

        return result;
    }

    private static float[] Voice(double seconds) => ResamplerTests.Sine(220, Rate, seconds, 0.25);

    private static float[] Silence(double seconds) => new float[(int)(Rate * seconds)];
}
