using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Foldwell.Audio;
using Foldwell.Storage;
using Foldwell.Views;
using Microsoft.Win32;
using NAudio.Wave;

namespace Foldwell;

public partial class MainWindow
{
    private readonly AudioPlayer player = new();
    private bool updatingPosition;
    private CancellationTokenSource? waveformLoad;
    private Choice<Guid?>[] ProjectChoices() => workspace.Projects.Values.Where(project => !project.Archived && !workspace.ProjectIsTrashed(project.Id))
        .OrderBy(project => project.Name, StringComparer.CurrentCultureIgnoreCase)
        .Select(project => new Choice<Guid?>(project.Id, project.Name)).Prepend(new Choice<Guid?>(null, "Inbox")).ToArray();

    private void RefreshNoteComposeTools() => NoteComposeTools.Visibility =
        VisibleWhen(JournalAddButton.Visibility == Visibility.Visible && ReadViewer.Visibility != Visibility.Visible);

    internal static string Duration(TimeSpan duration) =>
        $"{(long)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}";

    private static string ShortTime(TimeSpan duration) => duration.TotalHours >= 1
        ? Duration(duration) : $"{duration.Minutes:00}:{duration.Seconds:00}";

    private void ShowRecording(Guid id)
    {
        editorNote = null;
        if (!workspace.Recordings.TryGetValue(id, out var entry))
            return;
        LoadTranscript(entry);
        RecordingCrumb.Text = $"{workspace.ProjectLabel(entry.ProjectId)}  /  Recordings" +
            (entry.State == EntryState.Trash ? "  /  Trash" : "");
        RecordingTitle.Text = entry.Title;
        RecordingMeta.Text = $"{entry.Created.LocalDateTime:f}  ·  {Duration(entry.Duration)}  ·  WAV" +
            (entry.Part > 1 ? $"  ·  Part {entry.Part}" : "") + (entry.Recovered ? "  ·  Recovered after interruption" : "");
        LoadRecordingButton.Content = player.Id == id && player.State == PlaybackState.Playing ? "Pause recording" : "Play recording";
        OpenAudioNoteButton.IsEnabled = entry.State != EntryState.Trash;
        OpenAudioNoteButton.ToolTip = "Create a note with this recording or reopen its audio note.";
        RecordingNotes.Children.Clear();
        var links = entry.NoteIds.ToHashSet();
        foreach (var note in workspace.Notes.Values.Where(note => note.Info.State != EntryState.Trash))
            if (Knowledge.Chunks(note).Any(chunk => chunk.Contains("audio:", StringComparison.OrdinalIgnoreCase)) &&
                Knowledge.Links(note).Any(link => Knowledge.LinkId(link.Url, "audio") == id))
                links.Add(note.Info.Id);
        foreach (var note in links.Select(noteId => workspace.Notes.GetValueOrDefault(noteId)).OfType<NoteFile>()
                     .Where(note => note.Info.State != EntryState.Trash))
            AddDocumentLink(RecordingNotes, note.Info.Title, new Document(note.Info.Id, false));
        if (RecordingNotes.Children.Count == 0) EmptyLabel(RecordingNotes, "No linked notes.");
        if (entry.SessionId is Guid session)
        {
            var related = workspace.Recordings.Values.Where(part => part.SessionId == session && part.Id != id &&
                part.State != EntryState.Trash).OrderBy(part => part.Part).ToArray();
            if (related.Length > 0)
            {
                var heading = new TextBlock { Text = "Other parts of this session", Margin = new Thickness(0, 15, 0, 5) };
                heading.SetResourceReference(StyleProperty, "Label");
                RecordingNotes.Children.Add(heading);
                foreach (var part in related)
                    AddDocumentLink(RecordingNotes, $"Part {part.Part}  ·  {Duration(part.Duration)}", new Document(part.Id, true));
            }
        }
    }

    private void PlayRecordingClick(object sender, RoutedEventArgs e)
    {
        if (document is { Audio: true } entry)
            Run(() => Play(entry.Id), "Play recording");
    }

    private void Play(Guid id, TimeSpan? start = null)
    {
        if (player.Id != id)
        {
            if (!workspace.Recordings.TryGetValue(id, out var recording))
                throw new FileNotFoundException("The recording could not be found.");
            var path = workspace.AudioPath(id);
            if (!File.Exists(path)) throw new FileNotFoundException("The original WAV could not be found.");
            LocalFiles.RequirePlainPath(path);
            player.Load(id, path);
            LoadWaveform(path);
            PlaybackTitle.Text = recording.Title;
            PlaybackTitle.ToolTip = PlaybackTitle.Text;
            PlayerDock.Visibility = Visibility.Visible;
        }
        if (start is TimeSpan seek)
        {
            player.Seek(seek);
            if (player.State != PlaybackState.Playing) player.Toggle();
        }
        else player.Toggle();
        UpdatePlayer();
    }

    private async void LoadWaveform(string path)
    {
        CancelWaveformLoad();
        var pending = new CancellationTokenSource();
        waveformLoad = pending;
        try
        {
            var peaks = await Task.Run(() => WaveformEnvelope.Read(path, cancellation: pending.Token), pending.Token);
            if (ReferenceEquals(waveformLoad, pending)) PositionSlider.SetPeaks(peaks);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (IsExpected(ex) || ex is FormatException)
        {
            if (ReferenceEquals(waveformLoad, pending))
                Status("The waveform could not be read. You can still seek in the recording.");
        }
        finally
        {
            if (ReferenceEquals(waveformLoad, pending)) waveformLoad = null;
            pending.Dispose();
        }
    }

    private void CancelWaveformLoad()
    {
        waveformLoad?.Cancel();
        waveformLoad = null;
        PositionSlider.SetPeaks([]);
    }

    private void UpdatePlayer()
    {
        UpdateNoteAudioPlayback();
        if (player.Id is null)
            return;
        var playing = player.State == PlaybackState.Playing;
        if (playing && !mediaTimer.IsEnabled) mediaTimer.Start();
        else if (!playing) mediaTimer.Stop();
        updatingPosition = true;
        try
        {
            var action = playing ? "Pause" : "Play";
            if (!Equals(PlayPauseButton.ToolTip, action))
            {
                PlayPauseButton.ToolTip = action;
                AutomationProperties.SetName(PlayPauseButton, action);
                PlaybackToggleGlyph.Data = (Geometry)FindResource(playing ? "CapturePauseGlyph" : "CaptureResumeGlyph");
            }
            PositionSlider.Maximum = Math.Max(.01, player.Duration.TotalSeconds);
            if (!PositionSlider.IsScrubbing && WindowState != WindowState.Minimized)
            {
                var position = player.Position;
                PositionSlider.Value = position.TotalSeconds;
                UpdatePlaybackTime(position);
            }
            if (document is { Audio: true } item && item.Id == player.Id)
                LoadRecordingButton.Content = playing ? "Pause recording" : "Play recording";
        }
        finally { updatingPosition = false; }
    }

    private void PlayPauseClick(object sender, RoutedEventArgs e) => Run(() => { player.Toggle(); UpdatePlayer(); }, "Playback");

    private void PositionChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!ready || updatingPosition || player.Id is null) return;
        UpdatePlaybackTime(TimeSpan.FromSeconds(e.NewValue));
        if (!PositionSlider.IsScrubbing) PlaybackSeekRequested(sender, EventArgs.Empty);
    }

    private void PlaybackSeekRequested(object? sender, EventArgs e) => Run(() =>
    {
        player.Seek(TimeSpan.FromSeconds(PositionSlider.Value));
        UpdatePlayer();
    }, "Seek recording");

    private void UpdatePlaybackTime(TimeSpan position)
    {
        var time = $"{ShortTime(position)} / {ShortTime(player.Duration)}";
        if (PlaybackTime.Text != time) PlaybackTime.Text = time;
    }

    private void ClosePlayerClick(object sender, RoutedEventArgs e) => ClosePlayer();

    private void ClosePlayer(bool remember = true)
    {
        CancelWaveformLoad();
        player.Dispose();
        UpdateNoteAudioPlayback();
        mediaTimer.Stop();
        PlayerDock.Visibility = Visibility.Collapsed;
        LoadRecordingButton.Content = "Play recording";
        if (remember) Remember(preferences);
    }

    private void RecordingActionsClick(object sender, RoutedEventArgs e)
    {
        if (document is not { Audio: true } doc)
            return;
        var entry = workspace.Recordings[doc.Id];
        var actions = new List<(string, Action)>
        {
            ("Export WAV", () => ExportAudio(entry)), ("Open original WAV", () => Run(() =>
            {
                var path = workspace.AudioPath(entry.Id);
                LocalFiles.RequirePlainPath(path);
                ShellOpen(path);
            }, "Open WAV"))
        };
        if (entry.State == EntryState.Trash)
        {
            actions.Add(("Restore recording", () => UpdateRecording(entry with { State = EntryState.Active })));
            actions.Add(("Delete WAV permanently", () => PurgeAudio(entry)));
        }
        else
        {
            actions.Add(("Rename recording", () => RenameAudio(entry)));
            actions.Add(("Move recording", () => MoveAudio(entry)));
            if (entry.NoteIds.Length > 0) actions.Add(("Remove a note association", () => UnlinkAudio(entry)));
            actions.Add(("Move to Trash", () => TrashRecording(entry.Id)));
        }
        Menu(RecordingActionsButton, actions.ToArray());
    }

    private void UpdateRecording(Recording entry) => Run(() =>
    {
        workspace.SaveRecording(entry);
        if (document is { Audio: true } current && current.Id == entry.Id) ShowRecording(entry.Id);
        RebuildTabs();
        RefreshLibrary();
        if (player.Id == entry.Id) PlaybackTitle.Text = entry.Title;
        Status("Recording updated.");
    }, "Update recording");

    private void RenameAudio(Recording entry)
    {
        var name = TextPrompt("Rename recording", "Name", entry.Title);
        if (name is not null) UpdateRecording(entry with { Title = name });
    }

    private void MoveAudio(Recording entry)
    {
        var target = Choose("Move recording", "Destination project", ProjectChoices());
        if (target is not null) UpdateRecording(entry with { ProjectId = target.Value });
    }

    private void UnlinkAudio(Recording entry)
    {
        var notes = entry.NoteIds.Select(id => new Choice<Guid>(id, workspace.Notes.GetValueOrDefault(id)?.Info.Title ?? "Removed note")).ToArray();
        var target = Choose("Remove note association", "Note", notes);
        if (target is not null) UpdateRecording(entry with { NoteIds = entry.NoteIds.Where(id => id != target.Value).ToArray() });
    }

    private async void ExportAudio(Recording entry)
    {
        if (busy)
            return;
        var picker = new SaveFileDialog
        {
            Title = "Export recording", Filter = "WAV audio|*.wav", FileName = LocalFiles.FileName(entry.Title) + ".wav",
            AddExtension = true, DefaultExt = ".wav", OverwritePrompt = false
        };
        if (picker.ShowDialog(this) != true)
            return;
        var exported = await DoWork("Exporting WAV…", () =>
        {
            Workspace.ExportFile(workspace.AudioPath(entry.Id), picker.FileName);
            return picker.FileName;
        });
        if (exported is not null) Status($"Exported to {exported}");
    }

    private void PurgeAudio(Recording entry) => Run(() =>
    {
        if (!LocalDialog.Confirm(this, "Delete recording", "Permanently delete this WAV, its recording entry, and any saved transcript?", "Delete"))
            return;
        if (player.Id == entry.Id) ClosePlayer();
        workspace.PurgeRecording(entry.Id);
        RemoveDocument(new Document(entry.Id, true));
        Status("Recording permanently deleted.");
    }, "Delete recording");

    private void LinkRecordingClick(object sender, RoutedEventArgs e)
    {
        if (document is not { Audio: true } doc)
            return;
        var entry = workspace.Recordings[doc.Id];
        if (entry.State == EntryState.Trash)
        {
            Status("Restore this recording before linking notes.", error: true);
            return;
        }
        var target = Choose("Link existing note", "Note", NoteChoices().Where(note => !entry.NoteIds.Contains(note.Value)).ToArray(),
            "Choose the note to associate with this recording.");
        if (target is not null) UpdateRecording(entry with { NoteIds = [..entry.NoteIds, target.Value] });
    }

    private void NewLinkedNoteClick(object sender, RoutedEventArgs e) => Run(() =>
    {
        if (document is not { Audio: true } doc || !TrySaveNote(showDialog: true))
            return;
        var recording = workspace.Recordings[doc.Id];
        if (recording.State == EntryState.Trash)
            throw new InvalidOperationException("Restore this recording before opening it as a note.");
        var note = FindAudioNote(recording.Id);
        if (note is not null)
        {
            OpenDocument(new Document(note.Info.Id, false));
            return;
        }
        note = workspace.CreateNote(recording.Title, AudioAttachment(recording), AudioNoteProject(recording.ProjectId), null);
        RebuildTree();
        OpenDocument(new Document(note.Info.Id, false), focus: true);
        Status("Created an audio note.");
    }, "Open as audio note");
}
