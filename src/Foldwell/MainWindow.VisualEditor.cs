using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using Foldwell.Storage;
using Foldwell.Views;

namespace Foldwell;

public partial class MainWindow
{
    private bool showMarkdown;
    private bool writingVisualSource;
    private (int Start, int Length) lastEditSelection;
    private DispatcherTimer? formatTimer;
    private readonly List<SourceEdit> visualUndo = [];
    private readonly Stack<SourceEdit> visualRedo = new();
    private DateTime lastTyping;

    private Control ActiveEditor => showMarkdown ? BodyBox : VisualBody;

    private (int Start, int Length) NoteSelection => ReadViewer.Visibility == Visibility.Visible
        ? lastEditSelection
        : showMarkdown ? (BodyBox.SelectionStart, BodyBox.SelectionLength) : VisualBody.SourceSelection;

    private string EditorSelectionText
    {
        get
        {
            var (start, length) = NoteSelection;
            var body = BodyBox.Text;
            return start >= 0 && length >= 0 && start <= body.Length - length ? body.Substring(start, length) : "";
        }
    }

    private void InitializeVisualEditor()
    {
        formatTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(270) };
        formatTimer.Tick += (_, _) =>
        {
            formatTimer.Stop();
            if (VisualBody.IsVisible) RefreshNoteProjection();
        };
        VisualBody.MarkdownChanged += edit =>
        {
            if (loadingEditor || editorNote is null || BodyBox.IsReadOnly) return;
            RecordVisualEdit(edit, typing: true);
            WriteNoteSource(VisualBody.Markdown);
            if (TouchesMarkdownSyntax(edit.Removed) || TouchesMarkdownSyntax(edit.Inserted))
            {
                formatTimer.Stop();
                formatTimer.Start();
            }
        };
        VisualBody.SelectionChanged += WikiCaretChanged;
        VisualBody.LostKeyboardFocus += WikiFocusLost;
        VisualBody.PreviewMouseLeftButtonDown += EditorLinkClick;
        VisualBody.CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, (_, e) =>
        {
            Run(() => Clipboard.SetText(EditorSelectionText), "Copy note text");
            e.Handled = true;
        }, (_, e) => { e.CanExecute = NoteSelection.Length != 0; e.Handled = true; }));
        VisualBody.CommandBindings.Add(new CommandBinding(ApplicationCommands.Cut, (_, e) =>
        {
            Run(() =>
            {
                Clipboard.SetText(EditorSelectionText);
                InsertText("");
            }, "Cut note text");
            e.Handled = true;
        }, (_, e) => { e.CanExecute = CanEditMedia && NoteSelection.Length != 0; e.Handled = true; }));
        VisualBody.CommandBindings.Add(new CommandBinding(ApplicationCommands.Undo, (_, e) =>
        {
            UndoVisualEdit(redo: false);
            e.Handled = true;
        }, (_, e) => { e.CanExecute = CanEditMedia && visualUndo.Count != 0; e.Handled = true; }));
        VisualBody.CommandBindings.Add(new CommandBinding(ApplicationCommands.Redo, (_, e) =>
        {
            UndoVisualEdit(redo: true);
            e.Handled = true;
        }, (_, e) => { e.CanExecute = CanEditMedia && visualRedo.Count != 0; e.Handled = true; }));
        AddFormatBinding(EditingCommands.ToggleBold, "**", "**", "Bold text");
        AddFormatBinding(EditingCommands.ToggleItalic, "*", "*", "Italic text");
        AddFormatBinding(EditingCommands.ToggleBullets, "- ", "", "List item");
        AddFormatBinding(EditingCommands.ToggleNumbering, "1. ", "", "List item");
        foreach (var command in new[] { EditingCommands.ToggleUnderline, EditingCommands.AlignCenter, EditingCommands.AlignJustify,
                     EditingCommands.AlignRight, EditingCommands.AlignLeft, EditingCommands.IncreaseFontSize, EditingCommands.DecreaseFontSize })
            VisualBody.CommandBindings.Add(new CommandBinding(command, (_, e) => e.Handled = true,
                (_, e) => { e.CanExecute = false; e.Handled = true; }));

        void AddFormatBinding(RoutedCommand command, string opening, string closing, string fallback) =>
            VisualBody.CommandBindings.Add(new CommandBinding(command, (_, e) =>
            {
                WrapSelection(opening, closing, fallback);
                e.Handled = true;
            }, (_, e) => { e.CanExecute = CanEditMedia; e.Handled = true; }));
    }

    private static bool TouchesMarkdownSyntax(string text) => text.AsSpan().IndexOfAny("\r\n#*_[]()\x60<>") >= 0;

    private void ResetVisualEditor()
    {
        formatTimer?.Stop();
        lastEditSelection = (0, 0);
        showMarkdown = false;
        ClearVisualHistory();
#if MERCURY_FULL
        VisualBody.ShowConceptMarks([]);
#endif
    }

    private void ToggleNoteSource()
    {
        if (planDrawingTool) SetPlanDrawing(false);
        var (start, length) = NoteSelection;
        showMarkdown = !showMarkdown;
        formatTimer?.Stop();
        HideWikiSuggestions();
        SetEditSurfaceVisibility(reading: false);
        RefreshNoteProjection();
        SelectNoteSource(start, length);
#if MERCURY_FULL
        RefreshNoteConceptHighlights();
#endif
    }

    private void SetEditSurfaceVisibility(bool reading)
    {
        BodyBox.Visibility = VisibleWhen(!reading && showMarkdown);
        VisualBody.Visibility = VisibleWhen(!reading && !showMarkdown);
    }

    private void SelectNoteSource(int start, int length = 0, bool focus = true)
    {
        start = Math.Clamp(start, 0, BodyBox.Text.Length);
        length = Math.Clamp(length, 0, BodyBox.Text.Length - start);
        lastEditSelection = (start, length);
        if (showMarkdown)
        {
            BodyBox.Select(start, length);
            if (focus)
            {
                BodyBox.Focus();
                var line = BodyBox.GetLineIndexFromCharacterIndex(start);
                if (line >= 0) BodyBox.ScrollToLine(line);
            }
        }
        else if (VisualBody.Visibility == Visibility.Visible)
        {
            if (focus) VisualBody.Focus();
            VisualBody.SelectSource(start, length);
        }
    }

    private void ReplaceNoteRange(int start, int length, string text)
    {
        if (!CanEditMedia) return;
        if (BodyBox.IsVisible)
        {
            BodyBox.Select(start, length);
            BodyBox.SelectedText = text;
            SelectNoteSource(start + text.Length);
        }
        else
        {
            ReplaceNoteBody(BodyBox.Text.Remove(start, length).Insert(start, text), start + text.Length);
            SelectNoteSource(start + text.Length);
        }
    }

    private void WriteNoteSource(string text)
    {
        writingVisualSource = true;
        try { BodyBox.Text = text; }
        finally { writingVisualSource = false; }
    }

    private void ReplaceNoteBody(string text, int caret) => ReplaceNoteBody(text, caret, recordHistory: true);

    private void ReplaceNoteBody(string text, int caret, bool recordHistory)
    {
        if (text == BodyBox.Text) return;
        if (recordHistory && !showMarkdown)
            RecordVisualEdit(SourceEdit.Between(BodyBox.Text, text), typing: false);
        if (showMarkdown)
        {
            BodyBox.SelectAll();
            BodyBox.SelectedText = text;
        }
        else WriteNoteSource(text);
        RefreshNoteProjection();
        SelectNoteSource(caret, focus: false);
#if MERCURY_FULL
        RefreshNoteConceptHighlights();
#endif
    }

    private void ClearVisualHistory()
    {
        visualUndo.Clear();
        visualRedo.Clear();
        lastTyping = default;
    }

    private void RecordVisualEdit(SourceEdit edit, bool typing)
    {
        var now = DateTime.UtcNow;
        if (typing && visualUndo.Count > 0 && now - lastTyping < TimeSpan.FromMilliseconds(760) &&
            visualUndo[^1] is { Removed.Length: 0 } previous && edit.Removed.Length == 0 &&
            previous.Start + previous.Inserted.Length == edit.Start && !edit.Inserted.Contains('\n'))
            visualUndo[^1] = previous with { Inserted = previous.Inserted + edit.Inserted };
        else
        {
            visualUndo.Add(edit);
            if (visualUndo.Count > 100) visualUndo.RemoveAt(0);
        }
        visualRedo.Clear();
        lastTyping = typing ? now : default;
    }

    private void UndoVisualEdit(bool redo)
    {
        if (redo && visualRedo.TryPop(out var next))
        {
            visualUndo.Add(next);
            Apply(next.Start, next.Removed.Length, next.Inserted);
        }
        else if (!redo && visualUndo.Count > 0)
        {
            var previous = visualUndo[^1];
            visualUndo.RemoveAt(visualUndo.Count - 1);
            visualRedo.Push(previous);
            Apply(previous.Start, previous.Inserted.Length, previous.Removed);
        }

        void Apply(int start, int length, string replacement)
        {
            lastTyping = default;
            ReplaceNoteBody(BodyBox.Text.Remove(start, length).Insert(start, replacement), start + replacement.Length, recordHistory: false);
            SelectNoteSource(start + replacement.Length);
        }
    }

#if MERCURY_FULL
    private void ShowVisualConceptMarks(ConceptMark[] marks) => VisualBody.ShowConceptMarks(marks);
#endif
}
