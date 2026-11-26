using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using Foldwell.Audio;
using Foldwell.Storage;
using Foldwell.Views;

namespace Foldwell.Checks;

internal static partial class Program
{
    private static void AudioNoteChecks(string temp, string shots)
    {
        Directory.CreateDirectory(shots);
        var app = CreateTestApplication();
        var path = Path.Combine(temp, "audio-note");
        const string manualText = "Keep this observation from the visit.";
        const string savedText = "LiDAR was checked before departure.";
        const string editedText = "LiDAR and the backup battery were checked before departure.";
        try
        {
            Guid noteId;
            using (var workspace = new Workspace(path))
            {
                var draft = workspace.BeginCapture("Field interview", null, null);
                var samples = new byte[PcmWave.SampleRate * sizeof(short) * 8];
                using (var wav = workspace.OpenCapturePart(draft)) wav.Append(samples, samples.Length);
                var recording = workspace.CompleteCapture(draft)!;
                workspace.SaveTranscript(recording.Id,
                    new TranscriptData(savedText, [new TranscriptSegment(0, 1, savedText)], DateTimeOffset.UtcNow, "Parakeet", Edited: true),
                    expected: null);
                var wavBytes = File.ReadAllBytes(workspace.AudioPath(recording.Id));
                var transcriptBytes = File.ReadAllBytes(workspace.TranscriptPath(recording.Id));

                var window = AudioNoteWindow(workspace, "Dark");
                OpenFixtureRecording(window);
                Click(Get<Button>(window, "OpenAudioNoteButton"));
                Pump();
                var note = workspace.Notes.Values.Single();
                noteId = note.Info.Id;
                Check(note.Info.Title == recording.Title && Knowledge.Links(note.Body).Any(link =>
                    Knowledge.LinkId(link.Url, Knowledge.AudioAttachmentKind) == recording.Id), "A standalone recording opens as a saved audio note");

                var source = Get<TextBox>(window, "BodyBox");
                var visual = Get<VisualNoteEditor>(window, "VisualBody");
                visual.SelectSource(visual.Markdown.Length, 0);
                visual.Selection.Text = "\n\n" + manualText;
                Pump();
                var beforeTranscript = source.Text;
                Shot(window, shots, "audio-note-edit-dark", 1120, 700);
                var play = Buttons(visual).Single(button => AutomationProperties.GetName(button) == "Play recording");
                Click(play);
                Pump(350);
                Check(Equals(play.Content, "Pause") && Get<FrameworkElement>(window, "PlayerDock").IsVisible &&
                    Get<PlaybackWaveform>(window, "PositionSlider").Value > 0,
                    "The Edit card plays the original WAV through the main player");

                Click(Buttons(visual).Single(button => Equals(button.Content, "View transcript")));
                Pump();
                var transcript = Get<TextBox>(window, "TranscriptBox");
                Check(transcript.IsVisible && transcript.Text == savedText && workspace.Notes[noteId].Body == beforeTranscript,
                    "Viewing a saved transcript opens its editor without changing the source note");
                transcript.Text = editedText;
                Click(Get<Button>(window, "CaptionBackButton"));
                Pump();
                Check(source.Text == beforeTranscript && workspace.ReadTranscript(recording.Id)?.Text == editedText &&
                    File.ReadAllBytes(workspace.AudioPath(recording.Id)).SequenceEqual(wavBytes),
                    "Editing the transcript saves separately and keeps the original note and WAV");
                Check(!File.ReadAllBytes(workspace.TranscriptPath(recording.Id)).SequenceEqual(transcriptBytes),
                    "Transcript edits are stored in the recording sidecar");

                Click(Buttons(visual).Single(button => Equals(button.Content, "View transcript")));
                Pump();
                var choose = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
                choose.Tick += (_, _) =>
                {
                    var dialog = window.OwnedWindows.OfType<LocalDialog>().SingleOrDefault();
                    if (dialog is null) return;
                    choose.Stop();
                    Click(Buttons(dialog).Single(button => Equals(button.Content, "Confirm")));
                };
                choose.Start();
                try { OpenHeaderMenuItem(window, "TranscriptActionsButton", "Append to an existing note…"); }
                finally { choose.Stop(); }
                var added = workspace.Notes[noteId].Body;
                Check(added.StartsWith(beforeTranscript, StringComparison.Ordinal) && added.Contains(editedText, StringComparison.Ordinal),
                    "The explicit append action adds the saved transcript to the existing note");
                Check(File.ReadAllBytes(workspace.AudioPath(recording.Id)).SequenceEqual(wavBytes) &&
                    workspace.ReadTranscript(recording.Id)?.Text == editedText,
                    "Opting into append preserves the WAV and corrected transcript");

                Click(Get<Button>(window, "CaptionBackButton"));
                Pump();
                Click(Get<Button>(window, "ReadTab"));
                Pump();
                var read = Get<RichTextBox>(window, "ReadViewer");
                var pause = Buttons(read).Single(button => AutomationProperties.GetName(button) == "Pause recording");
                Click(pause);
                Check(AutomationProperties.GetName(pause) == "Play recording" && Buttons(read).Count() == 1 &&
                    new TextRange(read.Document.ContentStart, read.Document.ContentEnd).Text.Contains(editedText, StringComparison.Ordinal),
                    "Read mode shows the transcript and retains playback without editing actions");

                Click(Get<Button>(window, "EditTab"));
                visual.SelectSource(source.Text.IndexOf(editedText, StringComparison.Ordinal), editedText.Length);
                visual.Selection.Text = savedText;
                Pump();
                OpenFixtureRecording(window);
                Click(Get<Button>(window, "OpenAudioNoteButton"));
                Pump();
                Check(workspace.Notes.Count == 1 && source.Text.Contains(savedText, StringComparison.Ordinal) &&
                    Buttons(visual).Any(button => Equals(button.Content, "View transcript")),
                    "Reopening the audio note keeps transcript edits and avoids duplicate notes or inserts");
                window.Close();
                Pump();
            }

            using var reopened = new Workspace(path);
            Check(reopened.Notes[noteId].Body.Contains(savedText, StringComparison.Ordinal) &&
                reopened.ReadTranscript(reopened.Recordings.Keys.Single()) is { Edited: true, Text: editedText },
                "Workspace restart keeps independent edits to the note and the original saved transcript");
            var light = AudioNoteWindow(reopened, "Light");
            OpenFixtureRecording(light);
            Click(Get<Button>(light, "OpenAudioNoteButton"));
            Click(Get<Button>(light, "ReadTab"));
            Shot(light, shots, "audio-note-read-light-compact", 390, 650);
            light.Close();
            JournalCaptureRecoveryChecks(temp);
        }
        finally { app.Shutdown(); }
    }

    private static void JournalCaptureRecoveryChecks(string temp)
    {
        var path = Path.Combine(temp, "journal-capture");
        const string body = "This entry was written before recording.";
        Guid noteId, recoveredId;
        using (var workspace = new Workspace(path))
        {
            var note = workspace.CreateNote("Journal interview", body, null, null);
            noteId = note.Info.Id;
            var window = AudioNoteWindow(workspace, "Dark");
            Click(Buttons(window).First(button => AutomationProperties.GetName(button) == note.Info.Title && button.IsVisible));
            Pump();
            OpenHeaderMenuItem(window, "WorkspaceMenuButton", "Settings");
            var settings = Get<ContentControl>(window, "SettingsHost");
            Click(Buttons(settings).Single(button => Equals(button.Content, "Playback")));
            Pump();
            Check(!Descendants<ComboBox>(settings).Any(picker => AutomationProperties.GetName(picker) == "Microphone"),
                "Playback settings expose no microphone selector");
            Check(Descendants<Slider>(settings).Any(slider => AutomationProperties.GetName(slider) == "Playback volume"),
                "Playback volume is available in Playback settings");
            Click(Buttons(settings).Single(button => AutomationProperties.GetName(button) == "Close settings"));
            Pump();
            Check(window.FindName("NoteRecordingControls") is null && workspace.Recordings.Count == 0,
                "Closing Settings returns to the note without starting a recording");
            var draft = workspace.BeginCapture("Saved journal audio", null, noteId, attachToJournal: true);
            var samples = new byte[PcmWave.SampleRate * sizeof(short) * 2];
            using (var wav = workspace.OpenCapturePart(draft)) wav.Append(samples, samples.Length);
            var saved = workspace.CompleteCapture(draft)!;
            Check(workspace.Notes[noteId].Body == body && Knowledge.HasAudioReference(workspace.Notes[noteId], saved.Id, Knowledge.AudioAttachmentKind),
                "Existing capture recovery attaches archived audio and preserves note prose");
            var interrupted = workspace.BeginCapture("Interrupted journal audio", null, noteId, attachToJournal: true);
            recoveredId = interrupted.Info.Id;
            using (var wav = workspace.OpenCapturePart(interrupted)) wav.Append(samples, samples.Length);
            window.Close();
            Pump();
        }
        using (var reopened = new Workspace(path))
        {
            Check(reopened.Recordings[recoveredId].Recovered && reopened.Notes[noteId].Body == body &&
                Knowledge.Links(reopened.Notes[noteId]).Count(link => Knowledge.LinkId(link.Url, "audio") == recoveredId) == 1,
                "An interrupted recording is restored to its originating note exactly once");
        }
        using var again = new Workspace(path);
        Check(again.Notes[noteId].Info.Spatial?.Items.Length == 3, "Reopening again keeps both distinct recording cards");
    }

    private static MainWindow AudioNoteWindow(Workspace workspace, string scheme)
    {
        var window = new MainWindow(workspace, new Preferences(Volume: 0, Ui: new InterfacePreferences(Scheme: scheme)), isolated: true)
        {
            ShowInTaskbar = false, ShowActivated = false, Width = 1120, Height = 700
        };
        window.Show();
        Pump();
        return window;
    }

    private static void OpenFixtureRecording(MainWindow window)
    {
        OpenWorkspaceMenuItem(window, "Recordings");
        Pump();
        var list = Get<ListBox>(window, "EntryList");
        list.SelectedIndex = 0;
        var enter = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, 0, Key.Enter)
            { RoutedEvent = Keyboard.KeyDownEvent };
        list.RaiseEvent(enter);
        Pump();
        Check(Get<FrameworkElement>(window, "RecordingPane").IsVisible, "Standalone recording remains accessible through recording history");
    }
}
