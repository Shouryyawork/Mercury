using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using Foldwell.Storage;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Foldwell;

public partial class MainWindow
{
    private sealed record WikiSuggestion(Note Note, string Title, string Location);
    private int wikiStart = -1;
    private bool insertingWiki;

    private void RefreshWikiSuggestions()
    {
        if (!ready || loadingEditor || reprojectingNote || insertingWiki || editorNote is null || BodyBox.IsReadOnly ||
            !ActiveEditor.IsVisible || !ActiveEditor.IsKeyboardFocused || NoteSelection.Length != 0)
        {
            HideWikiSuggestions();
            return;
        }
        var text = BodyBox.Text;
        var caret = NoteSelection.Start;
        var start = caret < 2 ? -1 : text.LastIndexOf("[[", caret - 1, Math.Min(caret, 200), StringComparison.Ordinal);
        if (start < 0 || start + 2 > caret || start > 0 && text[start - 1] == '\\')
        {
            HideWikiSuggestions();
            return;
        }
        var query = text[(start + 2)..caret];
        if (query.IndexOfAny(['[', ']', '|', '#', '\r', '\n']) >= 0)
        {
            HideWikiSuggestions();
            return;
        }
        var entries = workspace.Notes.Values.Select(file => file.Info)
            .Where(note => note.Id != editorNote.Info.Id && note.State != EntryState.Trash && !workspace.ProjectIsTrashed(note.ProjectId) &&
                Knowledge.Matches(query, note.Title, Place(note)))
            .OrderByDescending(note => note.Title.StartsWith(query, StringComparison.CurrentCultureIgnoreCase))
            .ThenByDescending(note => note.ProjectId == editorNote.Info.ProjectId)
            .ThenBy(note => note.Title, StringComparer.CurrentCultureIgnoreCase)
            .Take(8).Select(note => new WikiSuggestion(note, note.Title, Place(note))).ToArray();
        if (entries.Length == 0)
        {
            HideWikiSuggestions();
            return;
        }
        wikiStart = start;
        WikiSuggestions.ItemsSource = entries;
        WikiSuggestions.SelectedIndex = 0;
        var bounds = showMarkdown ? BodyBox.GetRectFromCharacterIndex(caret) :
            VisualBody.CaretPosition.GetCharacterRect(LogicalDirection.Forward);
        WikiPopup.PlacementTarget = ActiveEditor;
        WikiPopup.HorizontalOffset = bounds.IsEmpty ? 0 : Math.Max(0, bounds.Left);
        WikiPopup.VerticalOffset = bounds.IsEmpty ? 24 : bounds.Bottom + 5;
        WikiPopup.IsOpen = true;
    }

    private void HideWikiSuggestions()
    {
        wikiStart = -1;
        if (WikiPopup is not null)
            WikiPopup.IsOpen = false;
    }

    private void WikiCaretChanged(object sender, RoutedEventArgs e)
    {
        if (ready && !reprojectingNote && (WikiPopup.IsOpen || NoteSelection.Start >= 2))
            RefreshWikiSuggestions();
    }

    private void WikiFocusLost(object sender, KeyboardFocusChangedEventArgs e) => HideWikiSuggestions();

    private bool HandleWikiShortcut(KeyEventArgs e)
    {
        if (!WikiPopup.IsOpen || !ActiveEditor.IsKeyboardFocused || Keyboard.Modifiers != ModifierKeys.None)
            return false;
        switch (e.Key)
        {
            case Key.Down:
            case Key.Up:
                var index = (WikiSuggestions.SelectedIndex + (e.Key == Key.Down ? 1 : -1) + WikiSuggestions.Items.Count) % WikiSuggestions.Items.Count;
                WikiSuggestions.SelectedIndex = index;
                WikiSuggestions.ScrollIntoView(WikiSuggestions.SelectedItem);
                return true;
            case Key.Enter:
            case Key.Tab:
                if (WikiSuggestions.SelectedItem is WikiSuggestion entry)
                    AcceptWikiSuggestion(entry);
                return true;
            case Key.Escape:
                HideWikiSuggestions();
                return true;
            default:
                return false;
        }
    }

    private void WikiSuggestionClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(WikiSuggestions, source) is ListBoxItem { Content: WikiSuggestion entry })
        {
            e.Handled = true;
            AcceptWikiSuggestion(entry);
        }
    }

    private void AcceptWikiSuggestion(WikiSuggestion suggestion)
    {
        if (wikiStart < 0 || editorNote is null)
            return;
        var start = wikiStart;
        var end = NoteSelection.Start;
        if (BodyBox.Text.AsSpan(end).StartsWith("]]", StringComparison.Ordinal))
            end += 2;
        insertingWiki = true;
        try
        {
            HideWikiSuggestions();
            ReplaceNoteRange(start, end - start, workspace.WikiMarkup(editorNote.Info, suggestion.Note));
        }
        finally { insertingWiki = false; }
    }

    private void EditorLinkClick(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control || editorNote is null)
            return;
        var position = ReferenceEquals(sender, BodyBox) ? BodyBox.GetCharacterIndexFromPoint(e.GetPosition(BodyBox), snapToText: false) :
            VisualBody.GetPositionFromPoint(e.GetPosition(VisualBody), snapToText: false) is { } point ? VisualBody.SourceOffset(point) : -1;
        if (position < 0)
            return;
        var inline = Knowledge.Parse(BodyBox.Text).Descendants<Markdig.Syntax.Inlines.Inline>()
            .FirstOrDefault(part => part.Span.Start <= position && part.Span.End >= position &&
                (part is WikiLink || part is LinkInline { Url: not null }));
        if (inline is WikiLink wiki)
        {
            e.Handled = true;
            OpenWikiLink(wiki);
        }
        else if (inline is LinkInline { Url: { } url })
        {
            e.Handled = true;
            OpenMarkdownLink(url);
        }
    }

    private void OpenWikiLink(WikiLink link) => Run(() =>
    {
        if (editorNote is null || !TrySaveNote(showDialog: true))
            return;
        var source = editorNote.Info;
        var target = workspace.ResolveWiki(source, link.Target);
        if (target is null)
        {
            var candidates = workspace.WikiCandidates(source, link.Target);
            if (candidates.Length > 1)
            {
                var chosen = Choose("Choose linked note", "Matching notes", candidates.Select(note =>
                    new Choice<Guid>(note.Id, $"{note.Title}  ·  {Place(note)}")).ToArray());
                if (chosen is null)
                    return;
                var bindings = source.WikiBindings is null ? new Dictionary<string, Guid>() : new(source.WikiBindings);
                bindings[Workspace.WikiKey(link.Target)] = chosen.Value;
                UpdateNote(note => note with { WikiBindings = bindings });
                target = chosen.Value;
            }
            else
            {
                if (source.State == EntryState.Trash || link.Target.Length == 0 || link.Target.Contains('/') ||
                    source.WikiBindings?.ContainsKey(Workspace.WikiKey(link.Target)) == true)
                {
                    Status("The linked note is unavailable.", error: true);
                    return;
                }
                var name = link.Target.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? link.Target[..^3] : link.Target;
                var created = workspace.CreateNote(name, "", source.ProjectId, source.FolderId);
                target = created.Info.Id;
                var bindings = source.WikiBindings is null ? new Dictionary<string, Guid>() : new(source.WikiBindings);
                bindings[Workspace.WikiKey(link.Target)] = created.Info.Id;
                UpdateNote(note => note with { WikiBindings = bindings });
            }
        }
        var reading = ReadViewer.IsVisible;
        OpenDocument(new Document(target.Value, false));
        if (document?.Id != target)
            return;
        if (!string.IsNullOrWhiteSpace(link.Heading))
            JumpToHeading(link.Heading);
        else if (reading)
            SetReadMode(true);
    }, "Open linked note");

    private void JumpToHeading(string heading)
    {
        var name = heading.Split('#', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        var match = Knowledge.Parse(BodyBox.Text).Descendants<HeadingBlock>().FirstOrDefault(block =>
        {
            var text = string.Concat(block.Inline?.Descendants<LiteralInline>().Select(part => part.Content.ToString()) ?? []);
            return string.Equals(text, name, StringComparison.CurrentCultureIgnoreCase) || Knowledge.HeadingSlug(text) == name;
        });
        if (match is null)
        {
            Status("The linked note opened. Its heading could not be found.");
            return;
        }
        SetReadMode(false);
        SelectNoteSource(match.Span.Start);
        if (VisualBody.IsVisible) VisualBody.CaretPosition.Paragraph?.BringIntoView();
    }
}
