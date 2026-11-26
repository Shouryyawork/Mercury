using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using Foldwell.Storage;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Foldwell.Audio;

internal sealed record Microphone(string? Id, string Name)
{
    public override string ToString() => Name;
}

internal sealed class CaptureSession
{
    private readonly WasapiCapture input;
    private PcmWave? journal;
    private readonly CaptureDraft original;
    private CaptureDraft current;
    private readonly Func<CaptureDraft, PcmWave> openPart;
    private readonly long segmentFrames;
    private long sealedFrames;
    private readonly MMDevice device;
    private readonly object gate = new();
    private readonly TaskCompletionSource<Exception?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Exception? error;
    private bool paused;
    private bool stopping;
    private double level;
    public ConcurrentQueue<CaptureDraft> FinishedParts { get; } = new();
    public Task<Exception?> Completion => completion.Task;

    public static Microphone[] Microphones()
    {
        using var devices = new MMDeviceEnumerator();
        var microphones = new List<Microphone> { new(null, "Windows default") };
        foreach (var endpoint in devices.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
        {
            using (endpoint)
                microphones.Add(new Microphone(endpoint.ID, endpoint.FriendlyName));
        }
        return microphones.ToArray();
    }

    public CaptureSession(CaptureDraft draft, Func<CaptureDraft, PcmWave> openPart, string? endpointId,
        int segmentSeconds = 3600)
    {
        original = current = draft;
        this.openPart = openPart;
        segmentFrames = (long)PcmWave.SampleRate * segmentSeconds;
        if (segmentFrames <= 0)
            throw new ArgumentOutOfRangeException(nameof(segmentSeconds));
        using var devices = new MMDeviceEnumerator();
        device = endpointId is null ? devices.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia) : devices.GetDevice(endpointId);
        try
        {
            input = new WasapiCapture(device, useEventSync: true, audioBufferMillisecondsLength: 80)
            {
                WaveFormat = new WaveFormat(PcmWave.SampleRate, 16, 1)
            };
            try
            {
                journal = openPart(current);
                input.DataAvailable += OnData;
                input.RecordingStopped += OnStopped;
                try { input.StartRecording(); }
                catch { SealPart(); throw; }
            }
            catch { input.Dispose(); throw; }
        }
        catch { device.Dispose(); throw; }
    }

    public (TimeSpan Duration, double Level, bool Paused, bool Stopping) Snapshot()
    {
        lock (gate)
        {
            var current = level;
            level = 0;
            return (TimeSpan.FromSeconds((double)(sealedFrames + (journal?.Frames ?? 0)) / PcmWave.SampleRate),
                current, paused, stopping);
        }
    }

    public void TogglePause()
    {
        lock (gate)
        {
            if (stopping)
                return;
            paused = !paused;
            level = 0;
        }
    }

    public void Stop()
    {
        lock (gate)
        {
            if (stopping)
                return;
            stopping = true;
            input.StopRecording();
        }
    }

    private void OnData(object? sender, WaveInEventArgs args)
    {
        lock (gate)
        {
            if (paused || stopping)
                return;
            try
            {
                WriteSamples(args.Buffer, args.BytesRecorded);
                var peak = 0;
                for (var offset = 0; offset + 1 < args.BytesRecorded; offset += 2)
                {
                    var sample = BinaryPrimitives.ReadInt16LittleEndian(args.Buffer.AsSpan(offset, 2));
                    peak = Math.Max(peak, Math.Abs((int)sample));
                }
                level = Math.Max(level, peak / 32768.0);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = ex;
                stopping = true;
                input.StopRecording();
            }
        }
    }

    private void OnStopped(object? sender, StoppedEventArgs args)
    {
        lock (gate)
        {
            stopping = true;
            error ??= args.Exception;
            try { SealPart(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { error ??= ex; }
        }
        try { input.Dispose(); }
        catch (Exception ex) { error ??= ex; }
        finally
        {
            try { device.Dispose(); }
            finally { completion.TrySetResult(error); }
        }
    }

    private void WriteSamples(byte[] buffer, int count)
    {
        count -= count % 2;
        for (var offset = 0; offset < count;)
        {
            if (journal is null)
            {
                var part = current.Info.Part + 1;
                current = original with { Info = original.Info with
                {
                    Id = Guid.NewGuid(), Part = part, Created = DateTimeOffset.UtcNow,
                    Title = LocalFiles.CleanTitle(original.Info.Title[..Math.Min(original.Info.Title.Length, 145)] + $" · part {part}",
                        "Voice note")
                } };
                journal = openPart(current);
            }
            var take = (int)Math.Min(count - offset, (segmentFrames - journal.Frames) * 2);
            journal.Append(buffer, take, offset);
            offset += take;
            if (journal.Frames == segmentFrames)
                SealPart();
        }
    }

    private void SealPart()
    {
        if (journal is null)
            return;
        var part = journal;
        journal = null;
        sealedFrames += part.Frames;
        try { part.Dispose(); }
        finally { FinishedParts.Enqueue(current); }
    }
}

