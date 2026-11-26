using System.IO;
using System.Windows;
using System.Windows.Threading;
using Foldwell.Audio;
using Foldwell.Storage;
using Microsoft.Win32;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Foldwell;

public partial class MainWindow
{
    private CaptureSession? capture;
    private bool closeAfterRecording;

    private async void NewRecordingClick(object sender, RoutedEventArgs e)
    {
        if (capture is not null || busy || !TrySaveNote(showDialog: true)) return;
        var origin = workspace;
        var linked = document is { Audio: false } entry && origin.Notes.TryGetValue(entry.Id, out var note) &&
            CanEditAudioNote(note) ? note.Info : null;
        CaptureDraft? draft = null;
        CaptureSession? session = null;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        try
        {
            draft = origin.BeginCapture($"Recording · {DateTime.Now:MMM d, HH:mm}", linked?.ProjectId ?? TargetProject, linked?.Id);
            ClosePlayer();
            session = new CaptureSession(draft, origin.OpenCapturePart, preferences.MicrophoneId);
            capture = session;
            CaptureDock.Visibility = Visibility.Visible;
            RefreshRecordingActions();
            timer.Tick += (_, _) => UpdateCaptureControls();
            timer.Start();
            UpdateCaptureControls();
            PauseCaptureButton.Focus();
            var failure = await session.Completion;
            Recording? first = null;
            while (session.FinishedParts.TryDequeue(out var part))
            {
                var saved = origin.CompleteCapture(part);
                first ??= saved;
            }
            if (first is not null && !closeAfterRecording)
            {
                RefreshLibrary();
                OpenDocument(new Document(first.Id, true));
            }
            Status(failure is not null ? $"Recording stopped. {failure.Message}" :
                first is null ? "No audio was recorded." : "Recording saved.", error: failure is not null);
        }
        catch (Exception error) when (IsExpected(error))
        {
            if (session is null && draft is not null)
            {
                try { origin.CompleteCapture(draft); }
                catch (Exception recovery) when (IsExpected(recovery)) { Status($"Recording recovery pending. {recovery.Message}", error: true); }
            }
            ShowError("Record audio", error);
        }
        finally
        {
            timer.Stop();
            capture = null;
            CaptureDock.Visibility = Visibility.Collapsed;
            RefreshRecordingActions();
            if (closeAfterRecording) _ = Dispatcher.BeginInvoke(new Action(Close));
        }
    }

    private void UpdateCaptureControls()
    {
        if (capture is not { } session) return;
        var state = session.Snapshot();
        var label = state.Stopping ? "Saving" : state.Paused ? "Paused" : "Recording";
        CaptureClock.Text = $"{label} · {Duration(state.Duration)}";
        PauseCaptureButton.Content = state.Paused ? "Resume" : "Pause";
        PauseCaptureButton.IsEnabled = StopCaptureButton.IsEnabled = !state.Stopping;
    }

    private void PauseRecordingClick(object sender, RoutedEventArgs e)
    {
        capture?.TogglePause();
        UpdateCaptureControls();
    }

    private void StopRecordingClick(object sender, RoutedEventArgs e)
    {
        capture?.Stop();
        UpdateCaptureControls();
    }

    private void RefreshRecordingActions()
    {
        var visible = showingAudio && scope != Scope.Trash &&
            (selectedProject is null || !workspace.ProjectIsArchived(selectedProject) && !workspace.ProjectIsTrashed(selectedProject));
        NewRecordingButton.Visibility = VisibleWhen(visible);
        ImportRecordingButton.Visibility = VisibleWhen(visible && WorkspaceWidth >= 540);
        NewRecordingButton.IsEnabled = ImportRecordingButton.IsEnabled = capture is null && !busy;
    }

    private async void ImportRecordingClick(object sender, RoutedEventArgs e) => await PickRecordingAsync();

    private async Task PickRecordingAsync()
    {
        if (busy || capture is not null) return;
        var picker = new OpenFileDialog { Title = "Import a recording", CheckFileExists = true,
            Filter = "Audio files|*.wav;*.mp3;*.m4a;*.aac;*.wma;*.flac|All files|*.*" };
        if (picker.ShowDialog(this) != true) return;
        await ImportRecordingAsync(picker.FileName);
    }

    internal async Task<Recording?> ImportRecordingAsync(string filename)
    {
        if (busy || capture is not null) return null;
        var origin = workspace;
        var project = TargetProject;
        var staged = Path.Combine(Path.GetTempPath(), $"Mercury-import-{Guid.NewGuid():N}.wav");
        busy = true;
        RefreshRecordingActions();
        try
        {
            Status("Importing audio…");
            var path = LocalFiles.LocalPath(filename);
            LocalFiles.RequirePlainPath(path);
            await Task.Run(() =>
            {
                using WaveStream source = Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase)
                    ? new WaveFileReader(path) : new MediaFoundationReader(path);
                var samples = source.ToSampleProvider();
                if (samples.WaveFormat.Channels == 2)
                    samples = new StereoToMonoSampleProvider(samples);
                if (samples.WaveFormat.Channels != 1)
                    throw new InvalidDataException("Import requires a mono or stereo recording.");
                if (samples.WaveFormat.SampleRate != PcmWave.SampleRate)
                    samples = new WdlResamplingSampleProvider(samples, PcmWave.SampleRate);
                var pcm = new SampleToWaveProvider16(samples);
                using var output = new PcmWave(staged);
                var buffer = new byte[32000];
                for (int count; (count = pcm.Read(buffer, 0, buffer.Length)) > 0;) output.Append(buffer, count);
            });
            var draft = origin.BeginCapture(Path.GetFileNameWithoutExtension(path), project, null);
            await Task.Run(() =>
            {
                using var audio = new WaveFileReader(staged);
                using var part = origin.OpenCapturePart(draft);
                var buffer = new byte[32000];
                for (int count; (count = audio.Read(buffer, 0, buffer.Length)) > 0;) part.Append(buffer, count);
            });
            if (origin.CompleteCapture(draft) is not { } saved) throw new InvalidDataException("The selected file contains no audio.");
            busy = false;
            RefreshLibrary();
            OpenDocument(new Document(saved.Id, true));
            Status("Recording imported.");
            return saved;
        }
        catch (Exception error) when (IsExpected(error)) { ShowError("Import audio", error); return null; }
        finally
        {
            busy = false;
            RefreshRecordingActions();
            try { File.Delete(staged); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
