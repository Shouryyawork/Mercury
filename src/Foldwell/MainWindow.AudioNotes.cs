using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Foldwell.Storage;
using NAudio.Wave;

namespace Foldwell;

public partial class MainWindow
{
    private sealed record AudioNoteControls(Guid RecordingId, Button Play, Button? Transcript, TextBlock? PlayIndicator);
    private readonly HashSet<AudioNoteControls> visibleAudioCards = [];
    private Guid? playingNoteAudio;

    private static string AudioAttachment(Recording recording) => Knowledge.AudioAttachment(recording);

    private static string NoteTranscript(Recording recording, string text) =>
        $"## Transcript · {Knowledge.MakeLink(recording.Title, $"{Knowledge.AudioTranscriptKind}:{recording.Id:N}")}\n\n{text}";

    private static bool HasAudioAttachment(string body, Guid recordingId) =>
        Knowledge.HasAudioReference(body, recordingId, Knowledge.AudioAttachmentKind);

    private static string AppendAudioBlock(string body, string block, Guid recordingId, string kind) =>
        Knowledge.AppendAudioBlock(body, block, recordingId, kind);

    private bool CanEditAudioNote(NoteFile note) =>
        note.Info.State != EntryState.Trash && !workspace.ProjectIsTrashed(note.Info.ProjectId);

    private NoteFile AudioNoteDraft(NoteFile note) => editorNote?.Info.Id == note.Info.Id
        ? note with { Body = BodyBox.Text, Info = note.Info with { Title = TitleBox.Text, Spatial = spatialDraft } }
        : note;

    private bool WriteAudioNoteBody(NoteFile note, string body, int? caret = null)
    {
        if (editorNote?.Info.Id == note.Info.Id)
        {
            ReplaceNoteBody(body, caret ?? NoteSelection.Start);
            return TrySaveNote(showDialog: true);
        }
        workspace.SaveNote(note with { Body = body });
        return true;
    }

    private Guid? AudioNoteProject(Guid? project) =>
        workspace.ProjectIsArchived(project) || workspace.ProjectIsTrashed(project) ? null : project;

    private NoteFile? FindAudioNote(Guid recordingId) => workspace.Notes.Values
        .Where(note => CanEditAudioNote(note) && Knowledge.HasAudioReference(note, recordingId, Knowledge.AudioAttachmentKind))
        .OrderBy(note => note.Info.Plan is not null)
        .ThenBy(note => note.Info.State == EntryState.Archived)
        .ThenByDescending(note => note.Info.Modified).FirstOrDefault();

    private Choice<Guid>[] RecordingAttachmentChoices() => workspace.Recordings.Values
        .Where(entry => entry.State != EntryState.Trash && !workspace.ProjectIsTrashed(entry.ProjectId))
        .OrderByDescending(entry => entry.Created)
        .Select(entry => new Choice<Guid>(entry.Id, $"{entry.Title}  ·  {workspace.ProjectLabel(entry.ProjectId)}  ·  {Duration(entry.Duration)}"))
        .ToArray();

    private void InsertRecordingAttachment() => Run(() =>
    {
        if (editorNote is not { } note || !CanEditAudioNote(note)) return;
        var choice = Choose("Link a recording", "Recording", RecordingAttachmentChoices(), "Add a playable recording to this note.");
        if (choice is null || editorNote?.Info.Id != note.Info.Id) return;
        var recording = workspace.Recordings[choice.Value];
        var body = BodyBox.Text;
        if (Knowledge.HasAudioReference(AudioNoteDraft(note), recording.Id, Knowledge.AudioAttachmentKind))
        {
            Status("This recording is already attached to the note.");
            return;
        }

        var (start, length) = NoteSelection;
        var selectionEnd = Math.Clamp(start + length, 0, body.Length);
        var block = Knowledge.Parse(body).FirstOrDefault(block => block.Span.Start < selectionEnd && selectionEnd <= block.Span.End + 1);
        var offset = Math.Clamp(block is null ? selectionEnd : block.Span.End + 1, 0, body.Length);
        var markup = AudioAttachment(recording);
        var insertion = (offset == 0 ? "" : "\n\n") + markup + "\n\n";
        var updated = body.Insert(offset, insertion);
        var caret = offset + insertion.Length;
        if (!HasAudioAttachment(updated, recording.Id))
        {
            updated = AppendAudioBlock(body, markup, recording.Id, Knowledge.AudioAttachmentKind);
            caret = updated.Length;
        }
        if (WriteAudioNoteBody(note, updated, caret)) Status("Recording attached.");
    }, "Link a recording");

    private FrameworkElement CreateAudioNoteCard(Guid recordingId, bool editable, Guid? spatialItemId = null)
    {
        var recording = workspace.Recordings.GetValueOrDefault(recordingId);
        var origin = workspace;
        var note = editorNote;
        var title = recording?.Title ?? "Recording unavailable";
        var hasWav = recording is not null && File.Exists(origin.AudioPath(recordingId));
        var labels = new StackPanel();
        var heading = new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        labels.Children.Add(heading);
        var metadata = new TextBlock
        {
            Text = !hasWav ? "Original WAV unavailable" : $"WAV  ·  {Duration(recording!.Duration)}" +
                (recording.State == EntryState.Trash || origin.ProjectIsTrashed(recording.ProjectId) ? "  ·  In Trash" : ""),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0)
        };
        metadata.SetResourceReference(StyleProperty, "MutedText");
        labels.Children.Add(metadata);

        var actions = new WrapPanel { Margin = new Thickness(0, 7, 0, 0) };
        labels.Children.Add(actions);
        var play = new Button { MinWidth = 66, IsEnabled = hasWav, Margin = new Thickness(0, 2, 5, 0), ToolTip = title };
        play.Click += (_, _) => Run(() =>
        {
            if (ReferenceEquals(workspace, origin)) Play(recordingId);
        }, "Play recording");
        actions.Children.Add(play);

        Button? transcript = null;
        if (editable && note is not null && CanEditAudioNote(note))
        {
            if (recording is not null && recording.State != EntryState.Trash && !origin.ProjectIsTrashed(recording.ProjectId) &&
                File.Exists(origin.TranscriptPath(recordingId)))
            {
                transcript = new Button { Content = "View transcript", Margin = new Thickness(0, 2, 5, 0) };
                transcript.SetResourceReference(StyleProperty, "Ghost");
                transcript.Click += (_, _) =>
                {
                    var source = document;
                    if (!ReferenceEquals(workspace, origin) || busy || source != new Document(note.Info.Id, false)) return;
                    if (IsLoaded && workspace == origin && document == source
#if MERCURY_FULL
                        && !closeAfterAi
#endif
                        )
                        OpenRecordingTranscript(recordingId);
                };
                actions.Children.Add(transcript);
            }
            if (spatialItemId is null)
            {
                var menu = new Button { Content = "⋯", MinWidth = 32, Padding = new Thickness(6, 3, 6, 3), Margin = new Thickness(0, 2, 0, 0), ToolTip = "Recording actions" };
                menu.SetResourceReference(StyleProperty, "Ghost");
                AutomationProperties.SetName(menu, "Audio attachment actions");
                menu.Click += (_, _) =>
                {
                    if (!ReferenceEquals(workspace, origin)) return;
                    var items = new List<(string, Action)>();
                    if (recording is not null && !origin.ProjectIsTrashed(recording.ProjectId))
                        items.Add(("Open recording", () => OpenDocument(new Document(recordingId, true))));
                    items.Add(("Remove audio attachment", () => RemoveAudioAttachment(note.Info.Id, recordingId)));
                    Menu(menu, items.ToArray());
                };
                actions.Children.Add(menu);
            }
        }

        FrameworkElement card = labels;
        TextBlock? playIndicator = null;
        if (!editable)
        {
            actions.Children.Remove(play);
            labels.Children.Remove(actions);
            playIndicator = new TextBlock { FontSize = 15, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
            playIndicator.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
            var content = new DockPanel();
            DockPanel.SetDock(playIndicator, Dock.Left);
            content.Children.Add(playIndicator);
            content.Children.Add(labels);
            play.Content = content;
            play.Padding = new Thickness(10, 8, 10, 8);
            play.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            play.VerticalContentAlignment = VerticalAlignment.Stretch;
            play.SetResourceReference(StyleProperty, "Ghost");
            card = play;
        }
        else if (spatialItemId is null)
        {
            var border = new Border
            {
                Child = labels, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 10, 12, 10), MaxWidth = 440, HorizontalAlignment = HorizontalAlignment.Left
            };
            border.SetResourceReference(Border.BackgroundProperty, "Surface");
            border.SetResourceReference(Border.BorderBrushProperty, "Line");
            card = border;
        }
        var controls = new AudioNoteControls(recordingId, play, transcript, playIndicator);
        SetAudioCardPlayback(controls);
        card.Loaded += (_, _) =>
        {
            visibleAudioCards.Add(controls);
            SetAudioCardPlayback(controls);
        };
        card.Unloaded += (_, _) => visibleAudioCards.Remove(controls);
        return card;
    }

    private void UpdateNoteAudioPlayback()
    {
        var playing = player.State == PlaybackState.Playing ? player.Id : null;
        if (playing == playingNoteAudio) return;
        playingNoteAudio = playing;
        foreach (var controls in visibleAudioCards) SetAudioCardPlayback(controls);
    }

    private void SetAudioCardPlayback(AudioNoteControls controls)
    {
        var caption = playingNoteAudio == controls.RecordingId ? "Pause" : "Play";
        if (controls.PlayIndicator is { } indicator)
        {
            var status = $"{caption} recording";
            if (AutomationProperties.GetName(controls.Play) != status)
            {
                AutomationProperties.SetName(controls.Play, status);
                indicator.Text = caption == "Play" ? "▶" : "Ⅱ";
            }
            return;
        }
        if (Equals(controls.Play.Content, caption)) return;
        controls.Play.Content = caption;
        AutomationProperties.SetName(controls.Play, $"{caption} recording");
    }

    private void RemoveAudioAttachment(Guid noteId, Guid recordingId) => Run(() =>
    {
        if (editorNote is not { } note || note.Info.Id != noteId || !CanEditAudioNote(note)) return;
        var body = BodyBox.Text;
        var links = Knowledge.Links(body).Where(link => !link.IsImage && Knowledge.LinkId(link.Url, Knowledge.AudioAttachmentKind) == recordingId)
            .OrderByDescending(link => link.Span.Start).ToArray();
        if (links.Length == 0) return;
        foreach (var link in links) body = body.Remove(link.Span.Start, link.Span.Length);
        if (WriteAudioNoteBody(note, body, links[^1].Span.Start)) Status("Audio attachment removed from the note.");
    }, "Remove audio attachment");

}
