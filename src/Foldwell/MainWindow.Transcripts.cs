using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
#if MERCURY_FULL
using Foldwell.AI;
#endif
using Foldwell.Storage;
using Foldwell.Views;
using Microsoft.Win32;

namespace Foldwell;

public partial class MainWindow
{
    private TranscriptData? currentTranscript;
    private Guid? transcriptRecording;
    private bool loadingTranscript, transcriptDirty;
#if MERCURY_FULL
    private Guid? transcribing;
    private sealed record SpeechResult(string Text, TranscriptSegment[] Segments);
#endif

    private TranscriptData? ReadTranscript(Guid id) => workspace.ReadTranscript(id);

    private void LoadTranscript(Recording recording)
    {
#if MERCURY_FULL
        TranscribeButton.Visibility = VisibleWhen(recording.State != EntryState.Trash);
        TranscribeButton.IsEnabled = transcribing is null;
        CancelTranscriptionButton.Visibility = VisibleWhen(transcribing == recording.Id);
#endif
        if (transcriptRecording == recording.Id && transcriptDirty) return;
        loadingTranscript = true;
        try
        {
            transcriptRecording = recording.Id;
            transcriptDirty = false;
            currentTranscript = null;
            TranscriptBox.Clear();
            TranscriptActions.Visibility = TranscriptBox.Visibility = TranscriptPassages.Visibility = Visibility.Collapsed;
            TranscriptInfo.Text = "No saved transcript for this recording.";
            currentTranscript = ReadTranscript(recording.Id);
#if MERCURY_FULL
            TranscribeButton.Content = currentTranscript is null ? "Transcribe offline" : "Transcribe again";
            if (transcribing == recording.Id) TranscriptInfo.Text = "Transcribing locally…";
#endif
            if (currentTranscript is not { } transcript) return;
            TranscriptBox.Text = transcript.Text;
            TranscriptBox.IsReadOnly = recording.State == EntryState.Trash;
            TranscriptActions.Visibility = TranscriptBox.Visibility = Visibility.Visible;
#if MERCURY_FULL
            TranscriptConceptsButton.Visibility = VisibleWhen(recording.State != EntryState.Trash);
#endif
            TranscriptInfo.Text = transcript.Text.Length == 0 ? "No speech detected. You can edit this transcript." :
                transcript.Edited ? "Edited transcript saved locally." : "Transcript saved locally.";
            TranscriptPassageList.Children.Clear();
            foreach (var segment in transcript.Segments)
            {
                var preview = string.Join(" ", segment.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                if (preview.Length > 95) preview = preview[..95] + "…";
                var jump = SettingButton($"{Duration(TimeSpan.FromSeconds(segment.StartSeconds))}  ·  {preview}",
                    () => Run(() => Play(recording.Id, TimeSpan.FromSeconds(segment.StartSeconds)), "Play transcript passage"), "Nav");
                jump.ToolTip = segment.Text;
                TranscriptPassageList.Children.Add(jump);
            }
            TranscriptPassages.Visibility = VisibleWhen(transcript.Segments.Length > 0);
        }
        catch (Exception ex) when (IsExpected(ex)) { TranscriptInfo.Text = ex.Message; }
        finally
        {
            loadingTranscript = false;
#if MERCURY_FULL
            RefreshTranscriptConceptHighlights();
#endif
        }
    }

#if MERCURY_FULL
    private async void TranscribeClick(object sender, RoutedEventArgs e)
    {
        if (transcribing is not null || document is not { Audio: true } current || !TrySaveTranscript(showDialog: true)) return;
        var origin = workspace;
        if (!origin.Recordings.TryGetValue(current.Id, out var recording) || recording.State == EntryState.Trash ||
            origin.ProjectIsTrashed(recording.ProjectId)) return;
        var id = current.Id;
        try
        {
            var prior = origin.ReadTranscript(id);
            if (prior is not null && !LocalDialog.Confirm(this, "Transcribe again",
                "Replace the saved transcript, including any edits, with a new transcription?", "Transcribe again")) return;
            var wav = origin.AudioPath(id);
            LocalFiles.RequirePlainPath(wav);
            transcribing = id;
            TranscribeButton.IsEnabled = false;
            CancelTranscriptionButton.Visibility = Visibility.Visible;
            var result = await RunAiAsync<SpeechResult>(AiFeature.Speech, new { wavPath = wav },
                feedback: message => { if (document == current) TranscriptInfo.Text = message; });
            if (result is null || closeAfterAi || workspace != origin ||
                !origin.Recordings.TryGetValue(id, out var latest) || latest.State == EntryState.Trash ||
                origin.ProjectIsTrashed(latest.ProjectId)) return;
            if (origin.ReadTranscript(id)?.Modified != prior?.Modified || transcriptRecording == id && transcriptDirty)
            {
                Status("The transcript changed during recognition. Mercury kept your edits.");
                return;
            }
            if (result.Text is null || result.Segments is null || result.Segments.Any(segment =>
                segment is null || segment.Text is null || !double.IsFinite(segment.StartSeconds) || !double.IsFinite(segment.EndSeconds) ||
                segment.StartSeconds < 0 || segment.EndSeconds < segment.StartSeconds || segment.EndSeconds > latest.Duration.TotalSeconds + .1))
                throw new InvalidDataException("Parakeet returned invalid timing data.");
            origin.SaveTranscript(id, new TranscriptData(result.Text, result.Segments, DateTimeOffset.UtcNow,
                AiModels.Spec(AiFeature.Speech).Title), prior);
            RefreshLibrary();
            Status(result.Text.Length > 0 ? "Transcript saved locally." : "Parakeet detected no speech.");
        }
        catch (Exception error) when (IsExpected(error)) { ShowError("Transcribe recording", error); }
        finally
        {
            transcribing = null;
            if (document is { Audio: true } shown && workspace.Recordings.TryGetValue(shown.Id, out var visible))
                LoadTranscript(visible);
        }
    }

    private void CancelTranscriptionClick(object sender, RoutedEventArgs e) => aiJobs.Cancel(AiFeature.Speech);
#endif

    private void TranscriptChanged(object sender, TextChangedEventArgs e)
    {
        if (!ready || loadingTranscript || currentTranscript is null || TranscriptBox.IsReadOnly) return;
        transcriptDirty = true;
        saveTimer.Stop();
        saveTimer.Start();
        TranscriptInfo.Text = "Saving transcript…";
#if MERCURY_FULL
        QueueConceptHighlights();
#endif
    }

    private bool TrySaveTranscript(bool showDialog)
    {
        if (!transcriptDirty || currentTranscript is null || transcriptRecording is not Guid id) return true;
        saveTimer.Stop();
        try
        {
            var updated = currentTranscript with { Text = TranscriptBox.Text, Edited = true, Modified = DateTimeOffset.UtcNow };
            workspace.SaveTranscript(id, updated, currentTranscript);
            currentTranscript = updated;
            transcriptDirty = false;
            TranscriptInfo.Text = "Edited transcript saved locally.";
            return true;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            TranscriptInfo.Text = "Transcript has unsaved changes. " + ex.Message;
            Status(TranscriptInfo.Text, error: true);
            if (showDialog) LocalDialog.Notice(this, "Save transcript",
                TranscriptInfo.Text + "\n\nUse Transcript actions to copy or export your draft.");
            return false;
        }
    }

    private void OpenRecordingTranscript(Guid id, string? phrase = null)
    {
        var target = new Document(id, true);
        OpenDocument(target);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (document != target) return;
            RecordingTranscriptHeading.BringIntoView();
            if (!TranscriptBox.IsVisible) return;
            TranscriptBox.Focus();
#if MERCURY_FULL
            if (phrase is not null && GetConceptMatcher(ConceptText.Phrase(phrase)).Match(TranscriptBox.Text) is { Success: true } exact)
            {
                TranscriptBox.Select(exact.Index, exact.Length);
                var line = TranscriptBox.GetLineIndexFromCharacterIndex(exact.Index);
                if (line >= 0) TranscriptBox.ScrollToLine(line);
            }
#endif
        }));
    }

    private void TranscriptActionsClick(object sender, RoutedEventArgs e)
    {
        if (document is not { Audio: true } entry || currentTranscript is null ||
            !workspace.Recordings.TryGetValue(entry.Id, out var recording)) return;
        var actions = new List<(string, Action)>
        {
            ("Copy transcript", () => Run(() => Clipboard.SetText(TranscriptBox.Text), "Copy transcript")),
            ("Export text…", () => ExportTranscript(recording)),
            ("Save as a new note", () => SaveTranscriptNote(recording, journal: false)),
            ("Save as a dated journal note", () => SaveTranscriptNote(recording, journal: true)),
            ("Append to an existing note…", () => AppendTranscriptNote(recording))
        };
        if (transcriptDirty) actions.Add(("Discard unsaved edits…", () => DiscardTranscriptEdits(recording)));
        Menu(TranscriptActionsButton, actions.ToArray());
    }

    private void DiscardTranscriptEdits(Recording recording)
    {
        if (!transcriptDirty || !LocalDialog.Confirm(this, "Discard unsaved edits",
                "Discard your unsaved transcript edits and reload the saved text?", "Discard"))
            return;
        transcriptDirty = false;
        LoadTranscript(recording);
    }

    private string TranscriptMarkdown(Recording recording) =>
        $"Recorded {recording.Created.LocalDateTime:g}\n\n{AudioAttachment(recording)}\n\n{NoteTranscript(recording, TranscriptBox.Text)}";

    private void SaveTranscriptNote(Recording recording, bool journal) => Run(() =>
    {
        if (!TrySaveTranscript(showDialog: true)) return;
        var title = journal ? $"{recording.Created.LocalDateTime:yyyy-MM-dd} · {recording.Title}" : $"{recording.Title} · Transcript";
        var note = workspace.CreateNote(title, TranscriptMarkdown(recording), AudioNoteProject(recording.ProjectId), null);
        RebuildTree();
        OpenDocument(new Document(note.Info.Id, false));
        Status("Saved transcript as a note linked to the recording.");
    }, "Save transcript note");

    private void AppendTranscriptNote(Recording recording) => Run(() =>
    {
        if (!TrySaveTranscript(showDialog: true)) return;
        var choice = Choose("Append transcript", "Destination note", NoteChoices());
        if (choice is null) return;
        var note = workspace.Notes[choice.Value];
        if (Knowledge.HasAudioReference(note, recording.Id, Knowledge.AudioTranscriptKind))
        {
            Status("This note already contains the transcript.");
            return;
        }
        var block = Knowledge.HasAudioReference(note, recording.Id, Knowledge.AudioAttachmentKind)
            ? NoteTranscript(recording, TranscriptBox.Text) : TranscriptMarkdown(recording);
        workspace.SaveNote(note with { Body = AppendAudioBlock(note.Body, block, recording.Id, Knowledge.AudioTranscriptKind) });
        Status($"Appended transcript to “{note.Info.Title}”.");
    }, "Append transcript");

    private void ExportTranscript(Recording recording) => Run(() =>
    {
        var picker = new SaveFileDialog
        {
            Title = "Export transcript", FileName = LocalFiles.FileName(recording.Title) + ".txt",
            Filter = "Text file|*.txt", DefaultExt = ".txt", AddExtension = true
        };
        if (picker.ShowDialog(this) != true) return;
        var path = LocalFiles.LocalPath(picker.FileName);
        if (LocalFiles.IsWithin(workspace.Root, path)) throw new IOException("Export the transcript outside the workspace.");
        LocalFiles.WriteText(path, TranscriptBox.Text);
        Status("Exported transcript.");
    }, "Export transcript");
}
