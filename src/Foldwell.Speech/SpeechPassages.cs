using NAudio.Wave;

namespace Foldwell.Speech;

internal sealed record AudioPassage(double StartSeconds, double EndSeconds, float[] Samples);

internal static class SpeechPassages
{
    private const float QuietLevel = 0.001f;

    // Read a bounded window even for recordings that last hours. Prefer cutting
    // between phrases and keep enough context to protect quiet leading sounds.
    public static IEnumerable<AudioPassage> Read(ISampleProvider source)
    {
        var sampleRate = source.WaveFormat.SampleRate;
        var channels = source.WaveFormat.Channels;
        if (sampleRate is < 8_000 or > 192_000 || channels is < 1 or > 32)
            throw new InvalidDataException("The WAV has an unsupported sample rate or channel count.");

        var frameSize = sampleRate / 50;
        var contextSamples = sampleRate / 5;
        var phrasePause = sampleRate * 3 / 5;
        var longPause = sampleRate * 3 / 2;
        var preferredLength = sampleRate * 8;
        var softLimit = sampleRate * 20;
        var hardLimit = sampleRate * 24;
        var input = new float[frameSize * channels];
        var window = new float[hardLimit + frameSize];
        var used = 0;
        var lastAudible = 0;
        long samplesRead = 0;

        while (true)
        {
            var read = source.Read(input, 0, input.Length);
            if (read == 0)
                break;
            if (read % channels != 0)
                throw new InvalidDataException("The WAV ends with an incomplete sample frame.");

            var frameSamples = read / channels;
            var level = CopyMono(input, read, channels, window.AsSpan(used, frameSamples));
            samplesRead += frameSamples;
            used += frameSamples;
            if (level >= QuietLevel)
                lastAudible = used;

            if (lastAudible == 0)
            {
                KeepContext();
                continue;
            }

            var trailingQuiet = used - lastAudible;
            if (trailingQuiet >= longPause || (used >= preferredLength && trailingQuiet >= phrasePause))
            {
                yield return Passage(lastAudible + contextSamples);
                KeepContext();
                lastAudible = 0;
            }
            else if (used >= hardLimit || (used >= softLimit && trailingQuiet >= sampleRate / 8))
            {
                yield return Passage(used);
                used = 0;
                lastAudible = 0;
            }
        }

        if (lastAudible > 0)
            yield return Passage(Math.Min(used, lastAudible + contextSamples));

        AudioPassage Passage(int length)
        {
            var start = samplesRead - used;
            // The minimum input gives the feature extractor enough frames. The
            // reported bounds continue to refer only to the recorded audio.
            var samples = new float[Math.Max(length, sampleRate / 3)];
            Array.Copy(window, samples, length);
            return new AudioPassage((double)start / sampleRate, (double)(start + length) / sampleRate, samples);
        }

        void KeepContext()
        {
            if (used <= contextSamples)
                return;

            Array.Copy(window, used - contextSamples, window, 0, contextSamples);
            used = contextSamples;
        }
    }

    private static double CopyMono(float[] input, int count, int channels, Span<float> output)
    {
        double sum = 0;
        double squares = 0;
        for (var i = 0; i < count; i += channels)
        {
            double mono = 0;
            for (var channel = 0; channel < channels; channel++)
            {
                var sample = input[i + channel];
                if (!float.IsFinite(sample))
                    throw new InvalidDataException("The WAV contains invalid audio samples.");

                mono += sample;
            }

            mono = Math.Clamp(mono / channels, -1, 1);
            output[i / channels] = (float)mono;
            sum += mono;
            squares += mono * mono;
        }

        var mean = sum / output.Length;
        return Math.Sqrt(Math.Max(0, squares / output.Length - mean * mean));
    }
}
