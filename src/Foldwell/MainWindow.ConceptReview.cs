using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Foldwell.Storage;
using Foldwell.Views;

namespace Foldwell;

public partial class MainWindow
{
    private enum ReviewChoice { Skip, Keep, Dismiss }

    private sealed record ReviewItem(string Key, string Phrase, ReviewChoice Saved, string? ScanHash = null);
    private sealed record DraftDecision(ReviewChoice Choice, string? ScanHash);
    private sealed record ReviewSnapshot(ConceptState State, ConceptScan? Scan, bool StaleScan, bool HasText,
        bool Editing, bool SuggestionsEnabled, ConceptSource? Analyzing);

    private sealed class ReviewDraft
    {
        public Dictionary<string, DraftDecision> Decisions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> AddedPhrases { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string ManualInput { get; set; } = "";
        public bool ShowDismissed { get; set; }

        public ReviewChoice ChoiceFor(ReviewItem item) =>
            Decisions.TryGetValue(item.Key, out var decision) && decision.ScanHash == item.ScanHash ? decision.Choice : item.Saved;
    }

    private readonly Dictionary<ConceptSource, ReviewDraft> conceptReviewDrafts = new();
    private ConceptReviewPane? conceptReview;
    private Workspace? conceptReviewWorkspace;
    private ConceptSource? openConceptReview, analyzingConceptSource;
    private ReviewSnapshot? conceptReviewSnapshot;
    private ReviewItem[] conceptReviewItems = [];
    private int conceptNoteDockRow;

    private void InitializeConceptReview()
    {
        conceptNoteDockRow = Grid.GetRow(ConceptNoteHost);
        EditorPane.SizeChanged += (_, _) => SizeConceptReview();
        RecordingPane.SizeChanged += (_, _) => SizeConceptReview();
        ConceptNoteHost.SizeChanged += (_, e) => { if (e.WidthChanged) SizeConceptReview(); };
        ConceptTranscriptHost.SizeChanged += (_, e) => { if (e.WidthChanged) SizeConceptReview(); };
    }

    private ConceptReviewPane CreateConceptReview()
    {
        var pane = new ConceptReviewPane();
        pane.CloseReview.Click += (_, _) => CloseConceptReview(returnFocus: true);
        pane.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            CloseConceptReview(returnFocus: true);
            e.Handled = true;
        };
        pane.FindSuggestions.Click += async (_, _) => await FindReviewSuggestionsAsync();
        pane.BrowseCatalog.Click += (_, _) => ManageConcepts();
        pane.AddSelection.Click += (_, _) =>
        {
            if (openConceptReview is not { } source) return;
            var selection = source.Transcript ? TranscriptBox.SelectedText : EditorSelectionText;
            if (string.IsNullOrWhiteSpace(selection))
            {
                SetReviewFeedback("Select a phrase in the text first.");
                return;
            }
            StageReviewPhrases(source, [selection]);
        };
        pane.AddManual.Click += (_, _) =>
        {
            if (openConceptReview is { } source && StageReviewPhrases(source, pane.ManualPhrases.Text.Split(
                ['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
                pane.ManualPhrases.Clear();
        };
        pane.ManualPhrases.TextChanged += (_, _) =>
        {
            if (openConceptReview is { } source) DraftFor(source).ManualInput = pane.ManualPhrases.Text;
            pane.AddManual.IsEnabled = !string.IsNullOrWhiteSpace(pane.ManualPhrases.Text);
        };
        pane.ToggleDismissed.Click += (_, _) =>
        {
            if (openConceptReview is not { } source) return;
            var draft = DraftFor(source);
            draft.ShowDismissed = !draft.ShowDismissed;
            ShowDismissedChoices(pane, draft);
        };
        pane.ApplyChoices.Click += (_, _) => ApplyConceptReview();
        return pane;
    }

    private void ReviewConceptsClick(object sender, RoutedEventArgs e)
        => OpenConceptReview();

    private void OpenConceptReview()
    {
        if (busy || VisibleConceptReviewSource() is not { } source) return;
        if (openConceptReview == source)
        {
            CloseConceptReview(returnFocus: true);
            return;
        }

        try
        {
            CloseConceptReview();
            var pane = conceptReview ??= CreateConceptReview();
            var host = ConceptHost(source);
            openConceptReview = source;
            pane.ManualPhrases.Text = DraftFor(source).ManualInput;
            pane.AddManual.IsEnabled = !string.IsNullOrWhiteSpace(pane.ManualPhrases.Text);
            host.Content = pane;
            host.Visibility = Visibility.Visible;
            if (source.Transcript) Mark(TranscriptConceptsButton, true);
            SizeConceptReview();
            RenderConceptReview(source);
            pane.ReviewScroll.ScrollToTop();
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (openConceptReview != source || !pane.IsVisible) return;
                pane.CloseReview.Focus();
                if (!source.Transcript) return;
                var bottom = pane.TranslatePoint(new Point(0, pane.ActualHeight), RecordingPane).Y;
                var hidden = bottom + 6 - RecordingPane.ViewportHeight;
                if (hidden > 0) RecordingPane.ScrollToVerticalOffset(RecordingPane.VerticalOffset + hidden);
            }));
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            CloseConceptReview(returnFocus: true);
            Status(ex.Message, error: true);
        }
    }

    private void CloseConceptReview(bool returnFocus = false)
    {
        if (!ReferenceEquals(conceptReviewWorkspace, workspace))
        {
            conceptReviewDrafts.Clear();
            conceptReviewWorkspace = workspace;
        }
        if (openConceptReview is not { } source) return;

        openConceptReview = null;
        conceptReviewSnapshot = null;
        conceptReviewItems = [];
        var host = ConceptHost(source);
        host.Visibility = Visibility.Collapsed;
        host.Content = null;
        conceptReview?.ManualPhrases.Clear();
        var opener = source.Transcript ? TranscriptConceptsButton : NoteActionsButton;
        if (source.Transcript) Mark(opener, false);
        if (returnFocus && opener.IsVisible) opener.Focus();
    }

    private void ForgetConceptReview(Guid id, bool transcript)
    {
        var source = new ConceptSource(id, transcript);
        if (openConceptReview == source) CloseConceptReview();
        conceptReviewDrafts.Remove(source);
    }

    private void SizeConceptReview()
    {
        if (conceptReview is not { } pane || openConceptReview is not { } source) return;
        var height = source.Transcript ? RecordingPane.ActualHeight : EditorPane.ActualHeight;
        var host = ConceptHost(source);
        if (host.ActualWidth > 0) pane.Width = Math.Min(host.ActualWidth, 760);
        if (source.Transcript)
        {
            pane.MaxHeight = Math.Clamp(height * .48, 122, 336);
            KeyboardNavigation.SetTabNavigation(pane, KeyboardNavigationMode.Continue);
            return;
        }

        // A short window uses the note's own surface instead of squeezing out its document and footer.
        var shortNote = height < 380;
        var overlay = shortNote && CanEditReview(source);
        Grid.SetRow(host, overlay ? 1 : conceptNoteDockRow);
        Grid.SetRowSpan(host, overlay ? conceptNoteDockRow : 1);
        Panel.SetZIndex(host, overlay ? 2 : 0);
        pane.MaxHeight = overlay ? 336 : shortNote ? 98 : Math.Clamp(height * .48, 122, 336);
        KeyboardNavigation.SetTabNavigation(pane, overlay ? KeyboardNavigationMode.Cycle : KeyboardNavigationMode.Continue);
    }

    private ContentControl ConceptHost(ConceptSource source) => source.Transcript ? ConceptTranscriptHost : ConceptNoteHost;

    private ConceptSource? VisibleConceptReviewSource()
    {
        if (document is not { } entry) return null;
        if (entry.Audio)
            return TranscriptBox.IsVisible && !TranscriptBox.IsReadOnly && transcriptRecording == entry.Id && currentTranscript is not null
                ? new ConceptSource(entry.Id, true) : null;
        return EditorPane.IsVisible && editorNote?.Info.Id == entry.Id && editorNote.Info.State != EntryState.Trash
            ? new ConceptSource(entry.Id, false) : null;
    }

    private bool CanEditReview(ConceptSource source) => source.Transcript || ReadViewer.Visibility != Visibility.Visible;

    private bool HasVisibleNoteConcepts(ConceptSource source) =>
        workspace.Concepts.Links.Any(link => link.Source == source && link.Decision != ConceptDecision.Rejected);

    private void UpdateConceptReviewVisibility()
    {
        var source = VisibleConceptReviewSource();
        if (EditorPane.IsVisible)
        {
            var editing = ReadViewer.Visibility != Visibility.Visible;
            var show = source is { } note && (editing || HasVisibleNoteConcepts(note));
            if (!show) source = null;
        }
        if (openConceptReview is not { } active) return;
        if (active != source) CloseConceptReview();
        else RenderConceptReview(active);
    }

    private ReviewDraft DraftFor(ConceptSource source)
    {
        if (!conceptReviewDrafts.TryGetValue(source, out var draft)) conceptReviewDrafts[source] = draft = new();
        return draft;
    }

    private static string ReviewKey(ConceptState state, string phrase) => ReviewKey(state.Find(phrase), phrase);

    private static string ReviewKey(ConceptDefinition? concept, string phrase) =>
        concept is null ? $"phrase:{phrase}" : $"concept:{concept.Id:N}";

    private void RenderConceptReview(ConceptSource source, bool force = false)
    {
        if (conceptReview is not { } pane || openConceptReview != source) return;
        var editing = CanEditReview(source);
        var text = editing ? ReadConceptDocument(source, useDraft: true)?.Text ?? "" : "";
        var savedScan = editing ? workspace.ReadConceptScan(source) : null;
        var scan = savedScan is not null && savedScan.DocumentHash == ConceptText.Hash(text) ? savedScan : null;
        var snapshot = new ReviewSnapshot(workspace.Concepts, scan, scan is null && savedScan is not null,
            !string.IsNullOrWhiteSpace(text), editing, ConceptSuggestionsEnabled, analyzingConceptSource);
        if (!force && snapshot == conceptReviewSnapshot) return;
        if (conceptReviewSnapshot is { } previous && previous.Editing != editing) SizeConceptReview();
        conceptReviewSnapshot = snapshot;

        var approved = snapshot.State.Links.Where(link => link.Source == source && link.Decision != ConceptDecision.Rejected)
            .Select(link => link.ConceptId).ToHashSet();
        pane.ReviewHeading.Text = editing ? "Concepts" : "Approved concepts";
        pane.ApprovedHeading.Visibility = VisibleWhen(editing);
        pane.ApprovedSection.Visibility = VisibleWhen(approved.Count > 0);
        pane.ApprovedLinks.Children.Clear();
        foreach (var concept in snapshot.State.Definitions.Where(concept => approved.Contains(concept.Id))
            .OrderBy(concept => concept.Label, StringComparer.CurrentCultureIgnoreCase))
        {
            var link = ConceptButton(concept.Label, () => ShowConceptDetails(concept.Id, readOnly: !editing), "Ghost");
            link.MinHeight = 28;
            link.Padding = new Thickness(7, 3, 7, 3);
            link.ToolTip = concept.Label;
            link.MaxWidth = 220;
            link.Content = new TextBlock { Text = concept.Label, TextTrimming = TextTrimming.CharacterEllipsis };
            AutomationProperties.SetName(link, $"Open concept {concept.Label}");
            pane.ApprovedLinks.Children.Add(link);
        }

        pane.EditReview.Visibility = pane.ReviewExtras.Visibility = pane.ReviewFooter.Visibility = VisibleWhen(editing);
        pane.FindSuggestions.Visibility = VisibleWhen(editing && snapshot.SuggestionsEnabled);
        pane.SuggestedRows.Children.Clear();
        pane.DismissedRows.Children.Clear();
        conceptReviewItems = [];
        if (!editing) return;

        var draft = DraftFor(source);
        var items = new Dictionary<string, ReviewItem>(StringComparer.OrdinalIgnoreCase);
        bool Approved(string phrase) => snapshot.State.Find(phrase) is { } concept && approved.Contains(concept.Id);

        foreach (var rejected in snapshot.State.Rejections.Where(rejected => rejected.Source == source && !Approved(rejected.Phrase))
            .OrderBy(rejected => rejected.Phrase, StringComparer.CurrentCultureIgnoreCase))
        {
            var key = ReviewKey(snapshot.State, rejected.Phrase);
            items.TryAdd(key, new ReviewItem(key, rejected.Phrase, ReviewChoice.Dismiss));
        }
        var suggestions = ReviewableSuggestions(snapshot.State, source, scan).Where(candidate => !Approved(candidate.Phrase)).ToArray();
        foreach (var candidate in suggestions)
        {
            var key = ReviewKey(snapshot.State, candidate.Phrase);
            items.TryAdd(key, new ReviewItem(key, candidate.Phrase, ReviewChoice.Skip, scan!.DocumentHash));
        }
        foreach (var phrase in draft.AddedPhrases.Where(phrase => !Approved(phrase)))
        {
            var key = ReviewKey(snapshot.State, phrase);
            items[key] = items.TryGetValue(key, out var existing) ? existing with { ScanHash = null } : new(key, phrase, ReviewChoice.Skip);
        }

        foreach (var (key, choice) in draft.Decisions.ToArray())
            if (!items.TryGetValue(key, out var item) || choice.ScanHash != item.ScanHash) draft.Decisions.Remove(key);
        conceptReviewItems = items.Values.ToArray();
        foreach (var item in conceptReviewItems)
            AddReviewChoiceRow(pane, draft, item);

        pane.FindSuggestions.IsEnabled = snapshot.Analyzing is null && snapshot.HasText;
        pane.FindSuggestions.Content = scan is null ? "Find suggestions" : "Refresh suggestions";
        pane.ReviewInstructions.Text = snapshot.Analyzing == source ? "Finding suggestions locally…" :
            suggestions.Length > 0 ? "Keep adds to the graph when applied." :
            !snapshot.SuggestionsEnabled ? "Enable concept suggestions under Local AI in Settings to find new phrases." :
            scan is not null ? "No suggestions are waiting for review." :
            snapshot.StaleScan ? "The text changed. Find suggestions for this version." :
            !snapshot.HasText ? "Add some text to find suggestions." : "Find important phrases in this text with local AI.";
        ShowDismissedChoices(pane, draft);
        UpdateReviewFeedback(pane, draft);
    }

    private void AddReviewChoiceRow(ConceptReviewPane pane, ReviewDraft draft, ReviewItem item)
    {
        var row = new Grid { Margin = new Thickness(0, 1, 0, 1) };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var phrase = new TextBlock { Text = item.Phrase, TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 2, 7, 2) };
        var choices = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        KeyboardNavigation.SetTabNavigation(choices, KeyboardNavigationMode.Once);
        choices.PreviewKeyDown += MoveReviewChoice;
        Grid.SetColumn(choices, 1);
        row.SizeChanged += (_, e) =>
        {
            var stacked = e.NewSize.Width < 210;
            if (Grid.GetRow(choices) == (stacked ? 1 : 0)) return;
            Grid.SetRow(choices, stacked ? 1 : 0);
            Grid.SetColumn(choices, stacked ? 0 : 1);
            Grid.SetColumnSpan(choices, stacked ? 2 : 1);
            Grid.SetColumnSpan(phrase, stacked ? 2 : 1);
        };
        foreach (var choice in Enum.GetValues<ReviewChoice>())
        {
            var selected = choice == draft.ChoiceFor(item);
            var option = new RadioButton { Content = choice.ToString(), GroupName = item.Key,
                Style = (Style)pane.FindResource("ConceptReviewChoice"), IsChecked = selected, IsTabStop = selected };
            AutomationProperties.SetName(option, $"{choice} {item.Phrase}");
            if (choice == ReviewChoice.Skip && item.Saved == ReviewChoice.Dismiss)
                AutomationProperties.SetHelpText(option, "Restore this phrase when choices are applied.");
            option.Checked += (_, _) =>
            {
                foreach (RadioButton peer in choices.Children) peer.IsTabStop = peer == option;
                if (choice == item.Saved) draft.Decisions.Remove(item.Key);
                else draft.Decisions[item.Key] = new(choice, item.ScanHash);
                UpdateReviewFeedback(pane, draft);
            };
            choices.Children.Add(option);
        }
        row.Children.Add(phrase);
        row.Children.Add(choices);
        var divider = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = row };
        divider.SetResourceReference(Border.BorderBrushProperty, "Line");
        (item.Saved == ReviewChoice.Dismiss ? pane.DismissedRows : pane.SuggestedRows).Children.Add(divider);
    }

    private static void MoveReviewChoice(object sender, KeyEventArgs e)
    {
        var direction = e.Key switch
        {
            Key.Left or Key.Up => -1,
            Key.Right or Key.Down => 1,
            _ => 0
        };
        if (direction == 0 || sender is not Panel group || e.OriginalSource is not RadioButton current) return;
        var count = group.Children.Count;
        var next = (RadioButton)group.Children[(group.Children.IndexOf(current) + direction + count) % count];
        next.IsChecked = true;
        next.Focus();
        e.Handled = true;
    }

    private static void ShowDismissedChoices(ConceptReviewPane pane, ReviewDraft draft)
    {
        var count = pane.DismissedRows.Children.Count;
        pane.ToggleDismissed.Content = $"{(draft.ShowDismissed ? "Hide" : "Show")} dismissed ({count})";
        pane.ToggleDismissed.Visibility = VisibleWhen(count > 0);
        pane.DismissedSection.Visibility = VisibleWhen(count > 0 && draft.ShowDismissed);
    }

    private void UpdateReviewFeedback(ConceptReviewPane pane, ReviewDraft draft)
    {
        var count = draft.Decisions.Count;
        pane.ApplyChoices.IsEnabled = count > 0 && analyzingConceptSource is null;
        SetReviewFeedback(count > 0 ? $"{count} {(count == 1 ? "change" : "changes")} ready to apply." : "Choose what enters the graph.");
    }

    private void SetReviewFeedback(string message, bool error = false)
    {
        if (conceptReview is not { } pane || openConceptReview is null) return;
        pane.ReviewFeedback.SetResourceReference(TextBlock.ForegroundProperty, error ? "Danger" : "Muted");
        pane.ReviewFeedback.Text = message;
    }

    private bool StageReviewPhrases(ConceptSource source, IEnumerable<string> input)
    {
        if (VisibleConceptReviewSource() != source || !CanEditReview(source)) return false;
        var phrases = input.Select(ConceptText.Phrase).ToArray();
        if (phrases.Length == 0 || phrases.Any(phrase => !ConceptText.IsValidPhrase(phrase)))
        {
            SetReviewFeedback("Each phrase needs letters or numbers and up to 160 characters.", error: true);
            return false;
        }

        var state = workspace.Concepts;
        var draft = DraftFor(source);
        var added = false;
        foreach (var phrase in phrases)
        {
            var concept = state.Find(phrase);
            if (concept is not null && state.Links.Any(link => link.Source == source && link.ConceptId == concept.Id &&
                link.Decision != ConceptDecision.Rejected)) continue;
            var key = ReviewKey(concept, phrase);
            draft.AddedPhrases.Add(phrase);
            draft.Decisions[key] = new(ReviewChoice.Keep, null);
            if (state.Rejections.Any(item => item.Source == source && ConceptText.Same(ReviewKey(state, item.Phrase), key)))
                draft.ShowDismissed = true;
            added = true;
        }
        RenderConceptReview(source, force: true);
        if (!added) SetReviewFeedback("Those phrases are already approved here.");
        return true;
    }

    private async Task FindReviewSuggestionsAsync()
    {
        if (openConceptReview is not { } source || VisibleConceptReviewSource() != source || !CanEditReview(source) ||
            analyzingConceptSource is not null || !ConceptSuggestionsEnabled || !CanRunAi()) return;
        try
        {
            if (!TrySaveNote(showDialog: true) || ReadConceptDocument(source, useDraft: true) is not { } item) return;
            if (string.IsNullOrWhiteSpace(item.Text)) { SetReviewFeedback("Add some text to find suggestions."); return; }
            analyzingConceptSource = source;
            RenderConceptReview(source);
            await AnalyzeConceptsAsync(item);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            Status(ex.Message, error: true);
        }
        finally
        {
            analyzingConceptSource = null;
            if (IsLoaded && openConceptReview is { } active) RenderConceptReview(active);
        }
    }

    private void ApplyConceptReview()
    {
        if (busy || openConceptReview is not { } source || VisibleConceptReviewSource() != source ||
            !CanEditReview(source) || analyzingConceptSource is not null) return;
        try
        {
            var snapshot = conceptReviewSnapshot;
            RenderConceptReview(source);
            if (snapshot != conceptReviewSnapshot)
            {
                SetReviewFeedback("Review the updated choices before applying.");
                return;
            }
            var draft = DraftFor(source);
            var changes = conceptReviewItems.Select(item => (item.Phrase, Saved: item.Saved, Choice: draft.ChoiceFor(item)))
                .Where(change => change.Saved != change.Choice).ToArray();
            if (changes.Length == 0 || !TrySaveNote(showDialog: true)) return;
            workspace.ReviewConcepts(source,
                changes.Where(change => change.Choice == ReviewChoice.Keep).Select(change => change.Phrase),
                changes.Where(change => change.Choice == ReviewChoice.Dismiss).Select(change => change.Phrase),
                changes.Where(change => change.Choice == ReviewChoice.Skip).Select(change => change.Phrase));
            draft.Decisions.Clear();
            draft.AddedPhrases.Clear();
            RefreshConceptHighlights();
            SetReviewFeedback("Choices applied.");
            Status("Concept choices saved locally.");
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            SetReviewFeedback(ex.Message, error: true);
            Status(ex.Message, error: true);
        }
    }
}
