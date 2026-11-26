using System.IO;
using NAudio.Wave;

namespace Foldwell.Audio;

/// <summary>A bounded-memory overview of the actual samples in a recording.</summary>
internal static class WaveformEnvelope
{
    internal static double[] Read(string path, int buckets = 768, CancellationToken cancellation = default)
    {
        if (buckets is < 1 or > 8192) throw new ArgumentOutOfRangeException(nameof(buckets));
        cancellation.ThrowIfCancellationRequested();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.SequentialScan);
        using var reader = new WaveFileReader(stream);
        var totalSamples = reader.Length / reader.WaveFormat.BlockAlign * reader.WaveFormat.Channels;
        var peaks = new double[buckets];
        if (totalSamples == 0) return peaks;
        var samples = reader.ToSampleProvider();
        var buffer = new float[16384];
        long sampleIndex = 0;
        int read;
        while ((read = samples.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellation.ThrowIfCancellationRequested();
            for (var i = 0; i < read; i++, sampleIndex++)
            {
                var bucket = (int)Math.Min(buckets - 1, sampleIndex * buckets / totalSamples);
                var value = Math.Abs((double)buffer[i]);
                if (double.IsFinite(value)) peaks[bucket] = Math.Max(peaks[bucket], Math.Min(1, value));
            }
        }
        return peaks;
    }
}
