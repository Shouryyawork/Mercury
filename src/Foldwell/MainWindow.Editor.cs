using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Foldwell.Storage;
using Foldwell.Views;

namespace Foldwell;

public partial class MainWindow
{
    private NoteFile? editorNote;
    private bool loadingEditor;
    private bool dirty;

    private void NewNoteClick(object sender, RoutedEventArgs e) => CreateNote();

    private void CreateNote() => Run(() =>
    {
        if (!TrySaveNote(showDialog: true))
            return;
        var note = workspace.CreateNote(null, "", TargetProject, TargetFolder);
        RebuildTree();
        OpenDocument(new Document(note.Info.Id, false), focus: true);
        Status("Note created.");
    }, "Create note");

    private void ShowNote(Guid id, bool focus)
    {
        if (!workspace.Notes.TryGetValue(id, out var note))
            return;
        loadingEditor = true;
        HideWikiSuggestions();
        try
        {
            editorNote = note;
            dirty = false;
            LoadSpatialDraft(note.Info);
            planDrawingTool = openPlanWithPen && note.Info.Plan is not null;
            ResetVisualEditor();
            TitleBox.Text = note.Info.Title;
            BodyBox.Text = note.Body;
            UpdateEditorMetadata();
            SetReadMode(note.Info.State == EntryState.Trash || note.Info.Plan is not null && !focus && !openPlanWithPen);
        }
        finally { loadingEditor = false; }
        if (focus)
        {
            TitleBox.Focus();
            TitleBox.SelectAll();
        }
    }

    private void UpdateEditorMetadata()
    {
        if (editorNote is null)
            return;
        var note = editorNote.Info;
        NoteCrumb.Text = Place(note) + (note.State == EntryState.Active ? "" : $"  /  {note.State}");
        NoteCrumb.ToolTip = NoteCrumb.Text;
        var readOnly = note.State == EntryState.Trash;
        TitleBox.IsReadOnly = readOnly || ReadViewer.Visibility == Visibility.Visible;
        VisualBody.IsReadOnly = BodyBox.IsReadOnly = readOnly;
        EditTab.Visibility = VisibleWhen(!readOnly && ReadViewer.Visibility == Visibility.Visible);
        ReadTab.Visibility = VisibleWhen(!readOnly && ReadViewer.Visibility != Visibility.Visible);
        RestoreNoteButton.Visibility = VisibleWhen(readOnly);
        var words = Regex.Matches(BodyBox.Text, @"\S+").Count;
        if (spatialDraft is { } layout)
            words += layout.Items.Where(item => item.Kind == SpatialKind.Text)
                .Sum(item => Regex.Matches(item.Markdown, @"\S+").Count);
        var tags = note.Tags.Length > 0 ? "  ·  " + string.Join("  ", note.Tags.Select(tag => "#" + tag)) : "";
        var flags = (note.Pinned ? "  ·  Pinned" : "") + (note.Favorite ? "  ·  Favorite" : "");
        var objects = spatialDraft is { Items.Length: > 1 } board ? $"  ·  {board.Items.Length - 1:N0} objects" : "";
        EditorFooter.Text = $"{words:N0} {(words == 1 ? "word" : "words")}{objects}{tags}{flags}";
        EditorFooter.ToolTip = EditorFooter.Text;
        RefreshPlanToolbar();
    }

    private void EditorChanged(object sender, TextChangedEventArgs e)
    {
        if (!ready || loadingEditor || editorNote is null)
            return;
        MarkNoteDirty();
        if (sender == BodyBox)
        {
            QueueJournalLayout();
            if (!writingVisualSource)
            {
                ClearVisualHistory();
                if (VisualBody.IsVisible) RefreshNoteProjection();
            }
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(RefreshWikiSuggestions));
#if MERCURY_FULL
            QueueConceptHighlights();
#endif
        }
    }

    private void MarkNoteDirty()
    {
        dirty = true;
        Status("Saving note…");
        if (!saveTimer.IsEnabled) saveTimer.Start();
    }

    private bool TrySaveNote(bool showDialog)
    {
        if (!TrySaveTranscript(showDialog)) return false;
        if (!dirty || editorNote is null)
            return true;
        saveTimer.Stop();
        try
        {
            var oldTitle = editorNote.Info.Title;
            editorNote = workspace.SaveNote(editorNote with
            {
                Info = editorNote.Info with { Title = TitleBox.Text, Spatial = spatialDraft },
                Body = BodyBox.Text
            });
            dirty = false;
            Status("Saved locally.");
            UpdateEditorMetadata();
            if (oldTitle != editorNote.Info.Title)
            {
                RebuildTabs();
                RebuildTree();
                RefreshNoteComposeTools();
            }
            if (backlinksVisible) RefreshNoteLinks();
            return true;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            Status($"Note has unsaved changes. {ex.Message}", error: true);
            if (showDialog)
                LocalDialog.Notice(this, "Note has unsaved changes", ex.Message + "\n\nYou can export the current text from Note actions.");
            return false;
        }
    }

    private void EditClick(object sender, RoutedEventArgs e)
    {
        SetReadMode(false);
        ActiveEditor.Focus();
    }

    private void ReadClick(object sender, RoutedEventArgs e)
    {
        if (TrySaveNote(showDialog: true))
            SetReadMode(true);
    }

    private void SetReadMode(bool value)
    {
        if (value) planDrawingTool = false;
        var reading = ReadViewer.Visibility == Visibility.Visible;
        if (!reading && !loadingEditor)
            lastEditSelection = NoteSelection;
        HideWikiSuggestions();
        ReadViewer.Visibility = VisibleWhen(value);
        SetEditSurfaceVisibility(value);
        ShowSpatialPresentation(value);
        Mark(EditTab, !value);
        Mark(ReadTab, value);
        if (value || !showMarkdown && (loadingEditor || VisualBody.Markdown != BodyBox.Text))
            RefreshNoteProjection();
        if (!value && (reading || loadingEditor))
            SelectNoteSource(lastEditSelection.Start, lastEditSelection.Length, focus: false);
        UpdateEditorMetadata();
#if MERCURY_FULL
        RefreshNoteConceptHighlights();
#endif
        RefreshNoteComposeTools();
    }

    private void ToggleChecklist(int start)
    {
        if (editorNote?.Info.State != EntryState.Active && editorNote?.Info.State != EntryState.Archived)
            return;
        var text = BodyBox.Text;
        if (start < 0 || start + 2 >= text.Length || text[start] != '[' || text[start + 2] != ']' ||
            text[start + 1] is not (' ' or 'x' or 'X'))
            return;
        ReplaceNoteBody(text.Remove(start + 1, 1).Insert(start + 1, text[start + 1] == ' ' ? "x" : " "), start + 1);
        TrySaveNote(showDialog: true);
    }

    private void FormatClick(object sender, RoutedEventArgs e) => NoteMenu(FormatButton,
        [
            ("Heading", () => WrapSelection("## ", "", "Heading")),
            ("Bold", () => WrapSelection("**", "**", "Bold text")),
            ("Italic", () => WrapSelection("*", "*", "Italic text")),
            ("Checklist item", () => WrapSelection("- [ ] ", "", "Task")),
            ("Bullet", () => WrapSelection("- ", "", "List item")),
            ("Numbered item", () => WrapSelection("1. ", "", "List item")),
            ("Quote", () => WrapSelection("> ", "", "Quote")),
            ("Code block", () => WrapSelection("\n```\n", "\n```\n", "Code")),
            ("Table", () => InsertText("\n| Heading | Heading |\n| --- | --- |\n| Cell | Cell |\n"))
        ],
        [
            ("Link a note in text", InsertNoteLink),
            ("Insert web link…", InsertWebLink),
            ("Insert recording in text…", InsertRecordingAttachment)
        ]);

    private void WrapSelection(string before, string after, string fallback)
    {
        var (start, length) = NoteSelection;
        var text = length == 0 ? fallback : EditorSelectionText;
        InsertText(before + text + after);
        SelectNoteSource(start + before.Length, text.Length);
    }

    private void InsertText(string text)
    {
        var (start, length) = NoteSelection;
        ReplaceNoteRange(start, length, text);
    }

    private void InsertWebLink()
    {
        var address = TextPrompt("Insert web link", "Address", "https://");
        if (address is null)
            return;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        {
            Status("Enter a complete HTTP or HTTPS address.", error: true);
            return;
        }
        var selected = EditorSelectionText;
        InsertText(Knowledge.MakeLink(selected.Length == 0 ? uri.Host : selected,
            "<" + uri.AbsoluteUri + ">"));
    }

    private void InsertNoteLink()
    {
        if (editorNote is null || BodyBox.IsReadOnly)
            return;
        InsertText("[[");
        RefreshWikiSuggestions();
    }

    private Choice<Guid>[] NoteChoices(Guid? exclude = null) => workspace.Notes.Values.Where(note => note.Info.Id != exclude &&
        note.Info.State != EntryState.Trash && !workspace.ProjectIsTrashed(note.Info.ProjectId)).OrderBy(note => note.Info.Title, StringComparer.CurrentCultureIgnoreCase)
        .Select(note => new Choice<Guid>(note.Info.Id, $"{note.Info.Title}  ·  {Place(note.Info)}")).ToArray();

    private void EditNoteTags() => Run(() =>
    {
            if (editorNote is null || !TrySaveNote(showDialog: true))
            return;
        var text = TextPrompt("Edit note tags", "Comma-separated tags", string.Join(", ", editorNote.Info.Tags), allowEmpty: true);
        if (text is not null)
            UpdateNote(info => info with { Tags = Knowledge.Tags(text) });
    }, "Save tags");

    private void ManageTags() => Run(() =>
    {
        if (!TrySaveNote(showDialog: true))
            return;
        var choices = workspace.Notes.Values.SelectMany(note => note.Info.Tags).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.CurrentCultureIgnoreCase).Select(tag => new Choice<string>(tag, tag)).ToArray();
        var selected = Choose("Manage workspace tags", "Tag", choices);
        if (selected is null)
            return;
        var value = TextPrompt("Rename or remove tag", "New name", selected.Value, allowEmpty: true,
            description: "Leave the name blank to remove this tag from every note.");
        if (value is null)
            return;
        var replacement = Knowledge.Tags(value);
        if (replacement.Length > 1)
            throw new ArgumentException("Enter one tag name.");
        var affected = workspace.Notes.Values.Where(note => note.Info.Tags.Contains(selected.Value, StringComparer.OrdinalIgnoreCase)).ToArray();
        foreach (var file in affected)
        {
            var tags = file.Info.Tags.Where(tag => !tag.Equals(selected.Value, StringComparison.OrdinalIgnoreCase))
                .Concat(replacement).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            workspace.SaveNote(file with { Info = file.Info with { Tags = tags } });
        }
        RefreshLibrary();
        Status($"Updated tags on {affected.Length:N0} {(affected.Length == 1 ? "note" : "notes")}.");
    }, "Update workspace tags");

    private void NoteActionsClick(object sender, RoutedEventArgs e)
    {
        if (editorNote is null)
            return;
        var info = editorNote.Info;
        var actions = new List<(string, Action)>();
        var editing = ReadViewer.Visibility != Visibility.Visible;
#if MERCURY_FULL
        var showConcepts = VisibleConceptReviewSource() is { } source && (editing || HasVisibleNoteConcepts(source));
#endif
        var editable = info.State != EntryState.Trash;
        var primary = new List<(string, Action)>();
        if (editable && editing)
            primary.Add((showMarkdown ? "Visual editor" : "Markdown source", ToggleNoteSource));
#if MERCURY_FULL
        if (showConcepts)
            primary.Add((editing ? "Review concepts" : "View concepts", OpenConceptReview));
#endif
        if (editable) primary.Add(("Edit tags…", EditNoteTags));
#if MERCURY_FULL
        if (editable) primary.Add(("Ask AI", OpenNoteAssistant));
#endif
        if (info.State == EntryState.Trash)
        {
            actions.Add(("Restore note", () => RestoreNote(info.Id)));
        }
        else
        {
            actions.Add(("Rename note", RenameNote));
            actions.Add((info.Favorite ? "Remove from Favorites" : "Add to Favorites", () => FavoriteNote(info.Id)));
            actions.Add((info.Pinned ? "Unpin note" : "Pin note", () => UpdateNote(item => item with { Pinned = !item.Pinned })));
            actions.Add(("Move note", MoveNote));
            actions.Add(("Duplicate note", DuplicateNote));
            actions.Add((info.State == EntryState.Archived ? "Restore from Archive" : "Archive note",
                () => ChangeNoteState(info.State == EntryState.Archived ? EntryState.Active : EntryState.Archived)));
        }
        if (!ShowingPlan && editable && !workspace.HasUnavailableCanvas(info.Id) && !editing)
            primary.Add(("Plan Mode", OpenPlanMode));
        if (ShowingPlan && SourcePlanNote() is not null)
            primary.Add(("Open original note", OpenOriginalNote));
        if (Ui.Backlinks)
        {
            actions.Add(("Show backlinks", RevealInspector));
            if (info.State != EntryState.Trash) actions.Add(("Add backlink…", () => AddBacklink(info.Id)));
        }
        if (Ui.Graph && info.State != EntryState.Trash)
            actions.Add(("Show local graph", () => OpenGraph(info.Id)));
        actions.Add(("Export Markdown", ExportCurrentNote));
        if (dirty)
            actions.Add(("Discard unsaved edits", DiscardDraft));
        actions.Add(editable ? ("Move to Trash", () => TrashNote(info.Id)) : ("Delete permanently", PurgeCurrentNote));
        NoteMenu(NoteActionsButton, [.. actions], [.. primary]);
    }

    private void NoteMenu(FrameworkElement anchor, (string Label, Action Action)[] entries,
        (string Label, Action Action)[]? leading = null)
    {
        var popup = BuildMenu();
        PlaceMenuInWindow(popup, anchor, alignRight: anchor == NoteActionsButton || anchor == NoteZoomButton);
        if (leading is { Length: > 0 })
        {
            AddMenuItems(popup, leading);
            var separator = new Separator();
            separator.SetResourceReference(StyleProperty, "MenuSeparatorStyle");
            popup.Items.Add(separator);
        }
        AddMenuItems(popup, entries);
        popup.IsOpen = true;
    }

    private void DiscardDraft()
    {
        if (editorNote is null || !dirty || !LocalDialog.Confirm(this, "Discard unsaved edits", "Discard the unsaved edits in this note?", "Discard"))
            return;
        saveTimer.Stop();
        ShowNote(editorNote.Info.Id, focus: false);
        Status("Unsaved edits discarded.");
    }

    private void RenameNote()
    {
        if (editorNote is { } current) RenameNote(current.Info.Id);
    }

    private void RenameNote(Guid id) => Run(() =>
    {
        if (!TrySaveNote(showDialog: true) || !workspace.Notes.TryGetValue(id, out var file)) return;
        var name = TextPrompt("Rename note", "Name", file.Info.Title);
        if (name is null) return;
        if (editorNote?.Info.Id == id) { UpdateNote(note => note with { Title = name }); return; }
        workspace.SaveNote(file with { Info = file.Info with { Title = name } });
        RebuildTree();
        RebuildTabs();
        RefreshLibrary();
        if (graphActive) RefreshGraph();
        RefreshNoteLinks();
        Status("Note renamed.");
    }, "Rename note");

    private void UpdateNote(Func<Note, Note> update) => Run(() =>
    {
        if (editorNote is null || !TrySaveNote(showDialog: true))
            return;
        editorNote = workspace.SaveNote(editorNote with { Info = update(editorNote.Info) });
        loadingEditor = true;
        TitleBox.Text = editorNote.Info.Title;
        loadingEditor = false;
        UpdateEditorMetadata();
        RebuildTree();
        RebuildTabs();
        RefreshNoteLinks();
        RefreshNoteComposeTools();
        Status("Note updated.");
    }, "Update note");

    private void MoveNote()
    {
        var locations = ProjectChoices().Select(choice => new Choice<(Guid? Project, Guid? Folder)>((choice.Value, null), choice.Label)).ToList();
        locations.AddRange(workspace.Folders.Values.Where(folder => !workspace.ProjectIsArchived(folder.ProjectId) &&
            !workspace.ProjectIsTrashed(folder.ProjectId))
            .Select(folder => new Choice<(Guid?, Guid?)>((folder.ProjectId, folder.Id),
                $"{workspace.ProjectLabel(folder.ProjectId)} / {workspace.FolderLabel(folder.Id)}"))
            .OrderBy(choice => choice.Label, StringComparer.CurrentCultureIgnoreCase));
        var selected = Choose("Move note", "Destination", locations.ToArray());
        if (selected is not null) UpdateNote(note => note with { ProjectId = selected.Value.Project, FolderId = selected.Value.Folder });
    }

    private void DuplicateNote() => Run(() =>
    {
        if (editorNote is null || !TrySaveNote(showDialog: true))
            return;
        var result = workspace.DuplicateNote(editorNote.Info.Id);
        RebuildTree();
        OpenDocument(new Document(result.Info.Id, false));
        Status("Note duplicated.");
    }, "Duplicate note");

    private void ChangeNoteState(EntryState state)
    {
        UpdateNote(note => note with { State = state, PreviousState = null });
    }

    private void PurgeCurrentNote()
    {
        if (editorNote is { } note) PurgeNote(note.Info.Id);
    }

    private void OpenMarkdownLink(string url) => Run(() =>
    {
        if (Knowledge.LinkId(url, "note") is Guid note)
        {
            if (!workspace.Notes.ContainsKey(note)) throw new FileNotFoundException("The linked note could not be found.");
            OpenDocument(new Document(note, false));
            var hash = url.IndexOf('#');
            if (document?.Id == note && hash >= 0 && hash < url.Length - 1)
                JumpToHeading(Uri.UnescapeDataString(url[(hash + 1)..]));
        }
        else if (Knowledge.LinkId(url, "audio") is Guid audio)
        {
            if (!workspace.Recordings.ContainsKey(audio)) throw new FileNotFoundException("The linked recording could not be found.");
            OpenDocument(new Document(audio, true));
        }
        else if (Knowledge.LinkId(url, "asset") is Guid asset)
            ShellOpen(workspace.AttachmentPath(asset) ?? throw new FileNotFoundException("The attachment could not be found."));
        else if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            ShellOpen(uri.AbsoluteUri);
    }, "Open link");

    private void RefreshNoteLinks()
    {
        if (!backlinksVisible)
            return;
        BacklinksList.Children.Clear();
        OutgoingList.Children.Clear();
        NoteAudioList.Children.Clear();
        AddBacklinkButton.Visibility = Visibility.Collapsed;
        if (document is not { Audio: false } entry || !workspace.Notes.TryGetValue(entry.Id, out var note))
        {
            EmptyLabel(BacklinksList, "Open a note to see its connections.");
            return;
        }
        AddBacklinkButton.Visibility = VisibleWhen(note.Info.State != EntryState.Trash);
        foreach (var source in workspace.Notes.Values.Where(source => source.Info.Id != entry.Id &&
                     source.Info.State != EntryState.Trash && !workspace.ProjectIsTrashed(source.Info.ProjectId) && LinksFor(source).Contains(entry.Id)))
            AddDocumentLink(BacklinksList, source.Info.Title, new Document(source.Info.Id, false));
        foreach (var target in LinksFor(note))
        {
            if (workspace.Notes.TryGetValue(target, out var file) && !workspace.ProjectIsTrashed(file.Info.ProjectId))
                AddDocumentLink(OutgoingList, file.Info.Title, new Document(target, false));
            else EmptyLabel(OutgoingList, "A linked note is unavailable.");
        }
        var audioIds = Knowledge.Links(note).Select(link => Knowledge.LinkId(link.Url, "audio")).OfType<Guid>().ToHashSet();
        foreach (var recording in workspace.Recordings.Values.Where(recording => recording.State != EntryState.Trash && !workspace.ProjectIsTrashed(recording.ProjectId) &&
                     (recording.NoteIds.Contains(entry.Id) || audioIds.Contains(recording.Id))).OrderByDescending(recording => recording.Created))
            AddDocumentLink(NoteAudioList, recording.Title, new Document(recording.Id, true));
        if (BacklinksList.Children.Count == 0) EmptyLabel(BacklinksList, "Links from other notes will appear here.");
        if (OutgoingList.Children.Count == 0) EmptyLabel(OutgoingList, "No note links yet.");
        if (NoteAudioList.Children.Count == 0) EmptyLabel(NoteAudioList, "No linked recordings.");
    }

    private void ShowBacklinksFor(Guid id)
    {
        if (document != new Document(id, false)) OpenDocument(new Document(id, false));
        if (document == new Document(id, false)) RevealInspector();
    }

    private void AddBacklinkClick(object sender, RoutedEventArgs e)
    {
        if (editorNote is { } note) AddBacklink(note.Info.Id);
    }

    private void AddBacklink(Guid targetId) => Run(() =>
    {
        if (!TrySaveNote(showDialog: true) || !workspace.Notes.TryGetValue(targetId, out var target) ||
            target.Info.State == EntryState.Trash || workspace.ProjectIsTrashed(target.Info.ProjectId)) return;
        var choices = NoteChoices(targetId).Where(choice => !LinksFor(workspace.Notes[choice.Value]).Contains(targetId)).ToArray();
        if (choices.Length == 0)
        {
            Status("Create another note to link here, or open an existing backlink.");
            return;
        }
        var selected = Choose("Add backlink", "Link from", choices, "Mercury adds a link to this note from the note you choose.");
        if (selected is null) return;
        var source = workspace.Notes[selected.Value];
        var link = workspace.WikiMarkup(source.Info, target.Info);
        var body = source.Body.Length == 0 ? link : source.Body + (source.Body.EndsWith('\n') ? "\n" : "\n\n") + link;
        workspace.SaveNote(source with { Body = body });
        ShowBacklinksFor(targetId);
        RefreshNoteLinks();
        Status($"Linked from “{source.Info.Title}”.");
    }, "Add backlink");

    private static void EmptyLabel(Panel panel, string message)
    {
        var text = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 4) };
        text.SetResourceReference(StyleProperty, "MutedText");
        panel.Children.Add(text);
    }

    private void AddDocumentLink(Panel panel, string title, Document entry)
    {
        var button = new Button { Content = new TextBlock { Text = title, TextTrimming = TextTrimming.CharacterEllipsis },
            HorizontalContentAlignment = HorizontalAlignment.Stretch, ToolTip = title };
        button.SetResourceReference(StyleProperty, "Nav");
        AutomationProperties.SetName(button, title);
        button.Click += (_, _) => OpenDocument(entry);
        panel.Children.Add(button);
    }
}
