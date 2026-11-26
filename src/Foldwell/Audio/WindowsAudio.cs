using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Foldwell.Audio;

internal sealed class AudioPlayer : IDisposable
{
    private WaveFileReader? source;
    private WasapiOut? output;
    private VolumeSampleProvider? gain;
    private double volume = .75;

    public Guid? Id { get; private set; }
    public PlaybackState State => output?.PlaybackState ?? PlaybackState.Stopped;
    public TimeSpan Position => source?.CurrentTime ?? TimeSpan.Zero;
    public TimeSpan Duration => source?.TotalTime ?? TimeSpan.Zero;
    public event EventHandler<StoppedEventArgs>? Stopped;

    public double Volume
    {
        get => volume;
        set
        {
            volume = Math.Clamp(value, 0, 1);
            if (gain is not null) gain.Volume = (float)volume;
        }
    }

    public void Load(Guid id, string path)
    {
        Dispose();
        try
        {
            source = new WaveFileReader(path);
            gain = new VolumeSampleProvider(source.ToSampleProvider()) { Volume = (float)volume };
            output = new WasapiOut(AudioClientShareMode.Shared, 100);
            output.Init(gain.ToWaveProvider());
            output.PlaybackStopped += OnStopped;
            Id = id;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Toggle()
    {
        if (output is null)
            return;
        if (State == PlaybackState.Playing)
            output.Pause();
        else
        {
            if (Position >= Duration)
                Seek(TimeSpan.Zero);
            output.Play();
        }
    }

    public void Seek(TimeSpan position)
    {
        if (source is null || output is null) return;
        var resume = State == PlaybackState.Playing;
        var time = TimeSpan.FromSeconds(Math.Clamp(position.TotalSeconds, 0, Duration.TotalSeconds));
        // Stop joins the playback thread and clears queued samples before moving the reader.
        output.Stop();
        source.CurrentTime = time;
        if (resume && time < Duration)
            output.Play();
    }

    private void OnStopped(object? sender, StoppedEventArgs args)
    {
        if (ReferenceEquals(sender, output))
            Stopped?.Invoke(this, args);
    }

    public void Dispose()
    {
        if (output is not null)
        {
            output.PlaybackStopped -= OnStopped;
            output.Dispose();
            output = null;
        }
        source?.Dispose();
        source = null;
        gain = null;
        Id = null;
    }
}
