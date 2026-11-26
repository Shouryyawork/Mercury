using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Foldwell.AI;
using Foldwell.Storage;
using Foldwell.Views;

namespace Foldwell;

public partial class MainWindow
{
    private sealed record ConceptDocument(ConceptSource Source, Guid? Project, string Title, string Text, NoteFile? Note = null)
    {
        internal string AnalysisText => Note is null ? Text : Knowledge.PlainText(Note);
        internal IEnumerable<string> Chunks => Note?.Info.Spatial is null ? [Text] : Knowledge.Chunks(Note);
    }
    private enum ConceptConnectionKind { Confirmed, Related, Exact, Suggested }
    private sealed record ConceptConnection(ConceptSource Source, Guid Concept, ConceptConnectionKind Kind, string? Phrase = null,
        ConceptSource? Evidence = null, double Score = 0);

    private readonly Dictionary<string, Regex> conceptMatchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<ConceptSource, (string Text, Dictionary<Guid, string> Matches)> occurrenceCache = new();
    private ConceptState? occurrenceState;
    private DispatcherTimer? conceptHighlightTimer;
    private System.Windows.Documents.FlowDocument? markedPreview;

    private ConceptDocument? ReadConceptDocument(ConceptSource source, bool useDraft = false)
    {
        if (source.Transcript)
        {
            if (!workspace.Recordings.TryGetValue(source.Id, out var audio) || audio.State == EntryState.Trash ||
                workspace.ProjectIsTrashed(audio.ProjectId) || !File.Exists(workspace.TranscriptPath(source.Id))) return null;
            if (useDraft && transcriptRecording == source.Id && currentTranscript is not null && RecordingPane.IsVisible)
                return new(source, audio.ProjectId, audio.Title, TranscriptBox.Text);
            var transcript = workspace.ReadTranscript(source.Id);
            return transcript is null ? null : new(source, audio.ProjectId, audio.Title, transcript.Text);
        }
        if (!workspace.Notes.TryGetValue(source.Id, out var note) || note.Info.State == EntryState.Trash ||
            workspace.ProjectIsTrashed(note.Info.ProjectId)) return null;
        if (useDraft && editorNote is { } draft && draft.Info.Id == source.Id && EditorPane.Visibility == Visibility.Visible)
            return NoteConceptDocument(draft with { Info = draft.Info with { Title = TitleBox.Text }, Body = BodyBox.Text });
        return NoteConceptDocument(note);
    }

    private static ConceptDocument NoteConceptDocument(NoteFile note) => new(new ConceptSource(note.Info.Id, false),
        note.Info.ProjectId, note.Info.Title, Knowledge.DocumentText(note), note);

    private IEnumerable<(ConceptSource Source, Guid? Project, DateTimeOffset Date, bool Archived)> ConceptDocumentKeys()
    {
        foreach (var note in workspace.Notes.Values)
            if (note.Info.State != EntryState.Trash && !workspace.ProjectIsTrashed(note.Info.ProjectId))
                yield return (new ConceptSource(note.Info.Id, false), note.Info.ProjectId, note.Info.Modified,
                    note.Info.State == EntryState.Archived || workspace.ProjectIsArchived(note.Info.ProjectId));
        foreach (var recording in workspace.Recordings.Values)
            if (recording.State != EntryState.Trash && !workspace.ProjectIsTrashed(recording.ProjectId) &&
                File.Exists(workspace.TranscriptPath(recording.Id)))
                yield return (new ConceptSource(recording.Id, true), recording.ProjectId, recording.Created,
                    recording.State == EntryState.Archived || workspace.ProjectIsArchived(recording.ProjectId));
    }

    private ConceptDocument? ReadOptionalConceptDocument(ConceptSource source, bool useDraft = false)
    {
        try { return ReadConceptDocument(source, useDraft); }
        catch (Exception ex) when (IsExpected(ex)) { return null; }
    }

    private static ConceptCandidate[] ReviewableSuggestions(ConceptState state, ConceptSource source, ConceptScan? scan)
    {
        if (scan is null) return [];
        var rejected = state.Rejections.Where(item => item.Source == source).Select(item => item.Phrase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return scan.Suggestions.Where(candidate => !rejected.Contains(candidate.Phrase) &&
            (state.Find(candidate.Phrase) is not { } concept ||
                !rejected.Contains(concept.Label) && !concept.Aliases.Any(rejected.Contains))).ToArray();
    }

    private async Task AnalyzeConceptsAsync(ConceptDocument item)
    {
        var origin = workspace;
        var state = origin.Concepts;
        var keys = ConceptDocumentKeys().ToArray();
        var contexts = keys.Where(key => key.Source != item.Source).OrderByDescending(key => key.Project == item.Project)
            .ThenBy(key => key.Archived).ThenByDescending(key => key.Date).ThenBy(key => key.Source.Key, StringComparer.Ordinal)
            .Select(key => ReadOptionalConceptDocument(key.Source)).OfType<ConceptDocument>()
            .Where(context => !string.IsNullOrWhiteSpace(context.Text)).Take(16).ToArray();
        var sameProject = keys.Where(key => key.Project == item.Project).Select(key => key.Source).ToHashSet();
        var approved = state.Definitions.OrderBy(concept => concept.Id)
            .Select(concept => new { id = concept.Id.ToString("N"), label = concept.Label }).ToArray();
        var preferred = state.Links.Where(link => link.Reviewed >= state.PreferenceStart && sameProject.Contains(link.Source) &&
                link.Decision != ConceptDecision.Rejected)
            .GroupBy(link => link.ConceptId).OrderByDescending(group => group.Count()).ThenBy(group => group.Key)
            .Select(group => state.Definitions.First(concept => concept.Id == group.Key).Label).ToArray();
        var rejected = state.Rejections.Where(rejection => rejection.Source == item.Source)
            .SelectMany(rejection => state.Find(rejection.Phrase) is { } known ? known.Aliases.Append(known.Label) : [rejection.Phrase])
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var deprioritized = state.Rejections.Where(rejection => rejection.Reviewed >= state.PreferenceStart &&
                rejection.Source != item.Source && sameProject.Contains(rejection.Source))
            .GroupBy(rejection => rejection.Phrase, StringComparer.OrdinalIgnoreCase).OrderByDescending(group => group.Count())
            .ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase).Select(group => group.Key).ToArray();
        var contextHashes = contexts.ToDictionary(context => context.Source.Key, context => ConceptText.Hash(context.Text));
        var projectContextCount = contexts.Count(context => context.Project == item.Project);
        var documentHash = ConceptText.Hash(item.Text);
        var analysisKey = ConceptText.Hash(JsonSerializer.Serialize(new
        {
            protocol = 2, documentHash, contextHashes, projectContextCount, approved, rejected, preferred, deprioritized
        }));
        if (origin.ReadConceptScan(item.Source)?.AnalysisKey == analysisKey)
        {
            Status("Saved suggestions are up to date.");
            return;
        }
        var cacheDirectory = Path.Combine(origin.Root, ".ai-cache");
        LocalFiles.RequirePlainPath(origin.Root);
        Directory.CreateDirectory(cacheDirectory);
        LocalFiles.RequirePlainPath(cacheDirectory);
        var response = await RunAiAsync<ConceptScanResult>(AiFeature.Concepts, new
        {
            document = item.AnalysisText,
            contexts = contexts.Select(context => new { id = context.Source.Key, text = context.AnalysisText }).ToArray(),
            projectContextCount, approved, rejected, preferred, deprioritized, cacheDirectory
        });
        if (response is null || !IsLoaded || !ReferenceEquals(origin, workspace) || !ConceptSuggestionsEnabled ||
            ReadConceptDocument(item.Source) is null) return;
        var relationIds = contextHashes.Keys.Concat(approved.Select(concept => "concept:" + concept.id)).ToHashSet(StringComparer.Ordinal);
        var candidates = (response.Suggestions ?? []).Where(candidate => candidate is not null && candidate.Phrase is not null &&
                double.IsFinite(candidate.Score))
            .Select(candidate => candidate with { Phrase = ConceptText.Phrase(candidate.Phrase) })
            .Where(candidate => ConceptText.IsValidPhrase(candidate.Phrase) && item.Chunks.Any(GetConceptMatcher(candidate.Phrase).IsMatch))
            .OrderByDescending(candidate => candidate.Score).DistinctBy(candidate => candidate.Phrase, StringComparer.OrdinalIgnoreCase)
            .Take(18).Select(candidate => candidate with { Related = (candidate.Related ?? []).Where(related =>
                related is not null && related.Id is not null && relationIds.Contains(related.Id) && double.IsFinite(related.Score)).ToArray() })
            .ToArray();
        origin.SaveConceptScan(new ConceptScan(1, item.Source, documentHash, analysisKey, contextHashes, candidates));
        RefreshConceptHighlights();
        Status(candidates.Length == 0 ? "No new phrases found." : $"{candidates.Length} concept suggestions ready to review.");
    }

    private Regex GetConceptMatcher(string phrase)
    {
        if (conceptMatchers.TryGetValue(phrase, out var existing)) return existing;
        if (conceptMatchers.Count > 2000) conceptMatchers.Clear();
        return conceptMatchers[phrase] = ConceptText.Matcher(phrase);
    }

    private (string Phrase, bool Confirmed)[] ConceptTerms(ConceptSource source, string text, bool includeSuggestions = true)
    {
        var state = workspace.Concepts;
        var scan = includeSuggestions && ConceptSuggestionsEnabled ? workspace.ReadConceptScan(source) : null;
        var candidates = scan is not null && scan.DocumentHash == ConceptText.Hash(text) ? ReviewableSuggestions(state, source, scan) : [];
        return state.Definitions.SelectMany(concept => concept.Aliases.Append(concept.Label)).Select(phrase => (Phrase: phrase, Confirmed: true))
            .Concat(candidates.Select(candidate => (candidate.Phrase, false)))
            .DistinctBy(item => item.Phrase, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private ConceptMark[] MarkConcepts(string text, (string Phrase, bool Confirmed)[] terms) => terms
        .SelectMany(term => GetConceptMatcher(term.Phrase).Matches(text).Select(match => new ConceptMark(match.Index, match.Length, term.Confirmed)))
        .OrderBy(mark => mark.Start).ThenBy(mark => mark.Confirmed).ToArray();

    private void RefreshNoteConceptHighlights()
    {
        if (!ready || editorNote is not { } note || !EditorPane.IsVisible) return;
        try
        {
            UpdateConceptReviewVisibility();
            var reading = ReadViewer.Visibility == Visibility.Visible;
            var terms = note.Info.State == EntryState.Trash ? [] :
                ConceptTerms(new ConceptSource(note.Info.Id, false), Knowledge.DocumentText(note with { Body = BodyBox.Text }),
                    includeSuggestions: !reading);
            if (!reading)
            {
                var marks = MarkConcepts(BodyBox.Text, terms);
                if (BodyBox.IsVisible) BodyBox.ShowConceptMarks(marks);
                if (VisualBody.IsVisible) ShowVisualConceptMarks(marks);
            }
            if (ReadViewer.Visibility == Visibility.Visible && ReadViewer.Document is { } preview && preview != markedPreview)
            {
                markedPreview = preview;
                if (terms.Length > 0) ConceptDecorations.MarkDocument(preview, text => MarkConcepts(text, terms),
                    (Brush)FindResource("Accent"), (Brush)FindResource("Muted"));
            }
        }
        catch (Exception ex) when (IsExpected(ex)) { Status(ex.Message, error: true); }
    }

    private void RefreshTranscriptConceptHighlights()
    {
        if (!ready || document is not { Audio: true } entry || !RecordingPane.IsVisible) return;
        try
        {
            UpdateConceptReviewVisibility();
            if (!TranscriptBox.IsVisible) return;
            var text = TranscriptBox.Text;
            var terms = TranscriptBox.IsReadOnly ? [] : ConceptTerms(new ConceptSource(entry.Id, true), text);
            TranscriptBox.ShowConceptMarks(MarkConcepts(text, terms));
        }
        catch (Exception ex) when (IsExpected(ex)) { Status(ex.Message, error: true); }
    }

    private void QueueConceptHighlights()
    {
        if (!ready) return;
        if (conceptHighlightTimer is null)
        {
            conceptHighlightTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(220) };
            conceptHighlightTimer.Tick += (_, _) =>
            {
                conceptHighlightTimer.Stop();
                if (!IsLoaded) return;
                if (EditorPane.IsVisible) RefreshNoteConceptHighlights();
                if (RecordingPane.IsVisible) RefreshTranscriptConceptHighlights();
            };
        }
        conceptHighlightTimer.Stop();
        conceptHighlightTimer.Start();
    }

    private void RefreshConceptHighlights()
    {
        if (editorNote is not null && ReadViewer.IsVisible) SetReadMode(true);
        else if (EditorPane.IsVisible) RefreshNoteConceptHighlights();
        if (RecordingPane.IsVisible) RefreshTranscriptConceptHighlights();
        if (graphActive) RefreshGraph();
    }

    private static TextBlock ConceptLabel(string text, string style = "MutedText")
    {
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        label.SetResourceReference(StyleProperty, style);
        return label;
    }

    private static Button ConceptButton(string label, Action action, string? style = null)
    {
        var button = new Button { Content = label, Margin = new Thickness(0, 0, 5, 3) };
        if (style is not null) button.SetResourceReference(StyleProperty, style);
        button.Click += (_, _) => action();
        return button;
    }

    private bool ChangeConcepts(Window owner, Action change)
    {
        try
        {
            change();
            RefreshConceptHighlights();
            Status("Concept choices saved locally.");
            return true;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            Status(ex.Message, error: true);
            LocalDialog.Notice(owner, "Concepts", ex.Message);
            return false;
        }
    }

    private ConceptConnection[] ConceptConnections(ConceptState state, ConceptDocument[] sources, bool showSuggestions, Guid? only = null)
    {
        if (!ReferenceEquals(occurrenceState, state))
        {
            occurrenceState = state;
            occurrenceCache.Clear();
        }
        if (state.Definitions.Length == 0) return [];
        var documents = sources.ToDictionary(item => item.Source);
        var definitions = state.Definitions.Where(concept => only is null || concept.Id == only).ToArray();
        var ids = definitions.Select(concept => concept.Id).ToHashSet();
        var reviewed = state.Links.Where(link => ids.Contains(link.ConceptId) && documents.ContainsKey(link.Source)).ToArray();
        var rejected = reviewed.Where(link => link.Decision == ConceptDecision.Rejected).Select(link => (link.Source, link.ConceptId)).ToHashSet();
        var connections = reviewed.Where(link => link.Decision != ConceptDecision.Rejected).ToDictionary(link => (link.Source, link.ConceptId),
            link => new ConceptConnection(link.Source, link.ConceptId, link.Decision == ConceptDecision.Confirmed ?
                ConceptConnectionKind.Confirmed : ConceptConnectionKind.Related));
        foreach (var item in sources)
        {
            if (!occurrenceCache.TryGetValue(item.Source, out var cached) || cached.Text != item.Text)
            {
                var matches = new Dictionary<Guid, string>();
                foreach (var concept in state.Definitions)
                    foreach (var phrase in concept.Aliases.Prepend(concept.Label))
                        if (item.Chunks.Select(chunk => GetConceptMatcher(phrase).Match(chunk)).FirstOrDefault(match => match.Success) is { } match)
                        {
                            matches[concept.Id] = match.Value;
                            break;
                        }
                occurrenceCache[item.Source] = cached = (item.Text, matches);
            }
            foreach (var (concept, phrase) in cached.Matches.Where(match => ids.Contains(match.Key)))
            {
                var key = (item.Source, concept);
                connections[key] = connections.TryGetValue(key, out var link) ? link with { Phrase = phrase } :
                    new ConceptConnection(item.Source, concept, ConceptConnectionKind.Exact, phrase);
            }
        }

        if (showSuggestions)
        {
            var hashes = new Dictionary<ConceptSource, string>();
            string Hash(ConceptDocument item)
            {
                if (!hashes.TryGetValue(item.Source, out var hash)) hashes[item.Source] = hash = ConceptText.Hash(item.Text);
                return hash;
            }
            var rejectedPhrases = state.Rejections.ToLookup(rejection => rejection.Source, rejection => rejection.Phrase);
            void Suggest(ConceptSource source, Guid concept, ConceptCandidate candidate, ConceptSource evidence, double score)
            {
                if (!ids.Contains(concept) || rejected.Contains((source, concept)) ||
                    rejectedPhrases[source].Any(phrase => state.Find(phrase)?.Id == concept)) return;
                var key = (source, concept);
                if (connections.TryGetValue(key, out var previous) && (previous.Kind != ConceptConnectionKind.Suggested || previous.Score >= score))
                    return;
                connections[key] = new ConceptConnection(source, concept, ConceptConnectionKind.Suggested, candidate.Phrase, evidence, score);
            }

            foreach (var item in sources)
            {
                if (workspace.ReadConceptScan(item.Source) is not { } scan || scan.DocumentHash != Hash(item)) continue;
                foreach (var candidate in ReviewableSuggestions(state, item.Source, scan))
                {
                    var known = state.Find(candidate.Phrase);
                    foreach (var similar in candidate.Related)
                    {
                        if (similar.Id.StartsWith("concept:", StringComparison.Ordinal) &&
                            Guid.TryParseExact(similar.Id.AsSpan(8), "N", out var concept))
                            Suggest(item.Source, concept, candidate, item.Source, similar.Score);
                        else if (known is not null && ConceptSource.FromKey(similar.Id) is { } related && related != item.Source &&
                            documents.TryGetValue(related, out var relatedItem) && scan.ContextHashes.TryGetValue(similar.Id, out var hash) &&
                            hash == Hash(relatedItem))
                            Suggest(related, known.Id, candidate, item.Source, similar.Score);
                    }
                }
            }
        }
        return connections.Values.ToArray();
    }

    private void ManageConceptsClick(object sender, RoutedEventArgs e) => ManageConcepts();

    private void ManageConcepts() => Run(() =>
    {
        var state = workspace.Concepts;
        var dialog = new LocalDialog(this, "Approved concepts", "Select a concept to explore its sources and edit its connections.");
        var search = new TextBox { MaxLength = 160 };
        var list = new ListBox { MinHeight = 80, MaxHeight = 275, DisplayMemberPath = nameof(ConceptDefinition.Label) };
        AutomationProperties.SetName(list, "Approved concepts");
        void Filter()
        {
            list.ItemsSource = state.Definitions.Where(item => Knowledge.Matches(search.Text, item.Label, string.Join(" ", item.Aliases)))
                .OrderBy(item => item.Label, StringComparer.CurrentCultureIgnoreCase).ToArray();
            if (list.Items.Count > 0) list.SelectedIndex = 0;
        }
        search.TextChanged += (_, _) => Filter();
        Filter();
        if (state.Definitions.Length > 0)
        {
            dialog.Add(search, "Search approved concepts");
            dialog.Add(list);
            dialog.FocusOn(search);
        }
        else dialog.Add(ConceptLabel("Approve a phrase from the Concepts button on a note or transcript to start the catalog."));
        dialog.Add(ConceptButton("Reset preference learning", () =>
        {
            if (LocalDialog.Confirm(dialog, "Reset preference learning", "Restart preference learning from your next choices?", "Reset"))
                ChangeConcepts(dialog, workspace.ResetConceptPreferences);
        }, "Ghost"));
        dialog.Buttons(state.Definitions.Length > 0 ? "Open concept" : "Done");
        if (dialog.ShowDialog() == true && list.SelectedItem is ConceptDefinition concept) ShowConceptDetails(concept.Id);
    }, "Approved concepts");

    private void ShowConceptDetails(Guid id, bool readOnly = false) => Run(() =>
    {
        var state = workspace.Concepts;
        if (state.Definitions.FirstOrDefault(concept => concept.Id == id) is not { } definition) return;
        var dialog = new LocalDialog(this, "Concept details");
        var body = new StackPanel();
        dialog.Add(body);
        ConceptConnection? open = null;
        var sources = ConceptDocumentKeys().Select(key => ReadOptionalConceptDocument(key.Source, useDraft: true))
            .OfType<ConceptDocument>().ToArray();
        var index = sources.ToDictionary(item => item.Source);
        void RefreshDetails()
        {
            body.Children.Clear();
            state = workspace.Concepts;
            definition = state.Definitions.First(concept => concept.Id == id);
            dialog.Title = definition.Label;
            body.Children.Add(ConceptLabel(definition.Label, "SectionTitle"));
            if (definition.Aliases.Length > 0)
                body.Children.Add(ConceptLabel("Also matches " + string.Join("  ·  ", definition.Aliases)));
            var actions = new WrapPanel { Margin = new Thickness(0, 8, 0, 6), Visibility = VisibleWhen(!readOnly) };
            actions.Children.Add(ConceptButton("Rename", () =>
            {
                var rename = new LocalDialog(dialog, "Rename concept", "The earlier phrase will be kept as an alias for exact matches.");
                var name = new TextBox { Text = definition.Label, MaxLength = 160 };
                rename.Add(name, "Concept name");
                rename.FocusOn(name);
                rename.Buttons("Rename", () => ChangeConcepts(rename, () => workspace.RenameConcept(id, name.Text)));
                if (rename.ShowDialog() == true) RefreshDetails();
            }));
            if (state.Definitions.Length > 1) actions.Children.Add(ConceptButton("Merge", () =>
            {
                var merge = new LocalDialog(dialog, "Merge concepts", $"Combine “{definition.Label}” and its links with an approved concept.");
                var target = new ComboBox { ItemsSource = state.Definitions.Where(concept => concept.Id != id)
                    .OrderBy(concept => concept.Label, StringComparer.CurrentCultureIgnoreCase).ToArray(),
                    DisplayMemberPath = nameof(ConceptDefinition.Label), SelectedIndex = 0 };
                merge.Add(target, "Keep this concept");
                merge.Buttons("Merge", () => target.SelectedItem is ConceptDefinition chosen &&
                    ChangeConcepts(merge, () => workspace.MergeConcepts(id, chosen.Id)));
                if (merge.ShowDialog() == true) dialog.Close();
            }));
            actions.Children.Add(ConceptButton("Remove", () =>
            {
                if (LocalDialog.Confirm(dialog, "Remove concept", $"Remove “{definition.Label}” and its concept links?", "Remove") &&
                    ChangeConcepts(dialog, () => workspace.RemoveConcept(id))) dialog.Close();
            }, "Ghost"));
            body.Children.Add(actions);
            var links = ConceptConnections(state, sources, showSuggestions: !readOnly, only: id)
                .OrderBy(link => link.Kind).ThenBy(link => index[link.Source].Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
            if (links.Length == 0) body.Children.Add(ConceptLabel("No available sources are connected yet."));
            foreach (var group in links.GroupBy(link => link.Kind))
            {
                var title = group.Key switch
                {
                    ConceptConnectionKind.Confirmed => "Confirmed sources",
                    ConceptConnectionKind.Related => "Approved AI relationships",
                    ConceptConnectionKind.Exact => "Exact occurrences",
                    _ => "AI-suggested relationships"
                };
                var header = ConceptLabel(title, "Label");
                header.Margin = new Thickness(0, 11, 0, 3);
                body.Children.Add(header);
                foreach (var link in group)
                {
                    var item = index[link.Source];
                    var row = new WrapPanel();
                    row.Children.Add(ConceptButton((item.Source.Transcript ? "Transcript · " : "Note · ") + item.Title,
                        () => { open = link; dialog.Close(); }, "Ghost"));
                    if (link.Kind == ConceptConnectionKind.Suggested)
                    {
                        row.Children.Add(ConceptButton("Approve link", () => Set(ConceptDecision.Related)));
                        row.Children.Add(ConceptButton("Reject link", () => Set(ConceptDecision.Rejected), "Ghost"));
                    }
                    else if (!readOnly && link.Kind is (ConceptConnectionKind.Confirmed or ConceptConnectionKind.Related))
                        row.Children.Add(ConceptButton("Unlink", () => Set(null), "Ghost"));
                    body.Children.Add(row);
                    if (link.Kind == ConceptConnectionKind.Suggested && link.Phrase is { } phrase && link.Evidence is { } evidence)
                    {
                        body.Children.Add(ConceptLabel($"Related to “{phrase}” in {index[evidence].Title}."));
                        if (evidence != item.Source)
                            body.Children.Add(ConceptButton("Open matching evidence", () =>
                            {
                                open = new ConceptConnection(evidence, id, ConceptConnectionKind.Exact, phrase);
                                dialog.Close();
                            }, "Ghost"));
                    }
                    else if (link.Phrase is { } exact)
                    {
                        var text = item.Chunks.FirstOrDefault(GetConceptMatcher(ConceptText.Phrase(exact)).IsMatch) ?? item.Text;
                        body.Children.Add(ConceptLabel(ConceptExcerpt(text, exact)));
                    }

                    void Set(ConceptDecision? value)
                    {
                        if (ChangeConcepts(dialog, () => workspace.SetConceptDecision(item.Source, id, value))) RefreshDetails();
                    }
                }
            }
            var dismissed = readOnly ? [] : state.Links.Where(link => link.ConceptId == id &&
                link.Decision == ConceptDecision.Rejected && index.ContainsKey(link.Source)).ToArray();
            if (dismissed.Length > 0) body.Children.Add(ConceptLabel("Rejected AI relationships", "Label"));
            foreach (var link in dismissed)
                body.Children.Add(ConceptButton($"Reconsider {index[link.Source].Title}", () =>
                {
                    if (ChangeConcepts(dialog, () => workspace.SetConceptDecision(link.Source, id, null))) RefreshDetails();
                }, "Ghost"));
        }

        RefreshDetails();
        dialog.Buttons("Done");
        dialog.ShowDialog();
        if (open is not null) OpenConceptSource(open.Source,
            open.Kind == ConceptConnectionKind.Suggested && open.Evidence != open.Source ? null : open.Phrase);
    }, "Open concept");

    private string ConceptExcerpt(string text, string phrase)
    {
        var match = GetConceptMatcher(ConceptText.Phrase(phrase)).Match(text);
        var start = match.Success ? Math.Max(0, match.Index - 42) : 0;
        return (start > 0 ? "…" : "") + Knowledge.Excerpt(text.Substring(start, Math.Min(170, text.Length - start))) +
            (text.Length - start > 170 ? "…" : "");
    }

    private void OpenConceptSource(ConceptSource source, string? phrase = null)
    {
        if (source.Transcript)
        {
            OpenRecordingTranscript(source.Id, phrase);
            return;
        }
        var target = new Document(source.Id, false);
        OpenDocument(target);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (document != target) return;
            var match = phrase is null ? null : GetConceptMatcher(ConceptText.Phrase(phrase)).Match(BodyBox.Text);
            SelectNoteSource(match is { Success: true } ? match.Index : 0, match is { Success: true } ? match.Length : 0);
        }));
    }
}
