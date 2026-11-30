using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;
using Foldwell.Storage;
using Foldwell.Views;

namespace Foldwell;

public partial class MainWindow
{
    private bool graphActive;
    private NoteGraph? graphPane;

    private void MountGraph()
    {
        if (graphPane is not null) return;
        graphPane = new NoteGraph { Name = "GraphPane" };
        AutomationProperties.SetAutomationId(graphPane, "GraphPane");
        RegisterName(graphPane.Name, graphPane);
        GraphHost.Content = graphPane;
    }

    private void ReleaseGraph()
    {
        graphSearchTimer?.Stop();
        if (graphPane is null) return;
        GraphHost.Content = null;
        UnregisterName(graphPane.Name);
        graphPane = null;
    }
    private bool graphInspector;
    private Guid? graphCenter;
    private DispatcherTimer? graphSearchTimer;

    private void OpenGraph(Guid? center = null)
    {
        if (!Ui.Graph || busy || !TrySaveNote(showDialog: true))
            return;
        var reveal = !graphActive;
#if MERCURY_FULL
        CloseConceptReview();
#endif
        LeaveSpatialNote();
        graphActive = true;
        graphCenter = center;
        document = null;
        editorNote = null;
        HideWikiSuggestions();
        CloseOverlay();
        LibraryPane.Visibility = EditorPane.Visibility = RecordingPane.Visibility = Visibility.Collapsed;
        MountGraph();
        GraphPage.Visibility = Visibility.Visible;
        LayoutPanes();
        GraphTitle.Text = center is Guid id && workspace.Notes.TryGetValue(id, out var note)
            ? $"Local graph · {note.Info.Title}" : "Knowledge graph";
        RebuildTabs();
        UpdateSidebarSelection();
        RefreshGraph();
        if (reveal) Views.Motion.Reveal(GraphPage);
        RefreshNoteLinks();
        RefreshNoteComposeTools();
        RememberLocation();
    }

    private void FitGraphClick(object sender, RoutedEventArgs e) => graphPane?.Fit();

    private void GraphOptionsClick(object sender, RoutedEventArgs e) =>
        GraphFilterBar.Visibility = GraphFilterBar.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;

    private void GraphFiltersChanged(object sender, RoutedEventArgs e)
    {
        if (!ready || !graphActive) return;
        if (sender != GraphSearch)
        {
            graphSearchTimer?.Stop();
            RefreshGraph();
            return;
        }
        if (graphSearchTimer is null)
        {
            graphSearchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(175) };
            graphSearchTimer.Tick += (_, _) =>
            {
                graphSearchTimer.Stop();
                if (graphActive && IsLoaded) RefreshGraph();
            };
        }
        graphSearchTimer.Stop();
        graphSearchTimer.Start();
    }

    private void RefreshGraph()
    {
        var query = GraphSearch.Text.Trim();
        var center = graphCenter is Guid id ? workspace.Notes.GetValueOrDefault(id) : null;
        bool Included(EntryState state, Guid? project) => state != EntryState.Trash && !workspace.ProjectIsTrashed(project) &&
            (center is not null || state == EntryState.Active && !workspace.ProjectIsArchived(project));
        var notes = workspace.Notes.Values.Where(file => Included(file.Info.State, file.Info.ProjectId)).ToArray();
        var recordings = workspace.Recordings.Values.Where(file => Included(file.State, file.ProjectId)).ToArray();
#if MERCURY_FULL
        var transcripts = recordings.Select(file => ReadOptionalConceptDocument(new ConceptSource(file.Id, true)))
            .OfType<ConceptDocument>().ToArray();
        ConceptState catalog;
        try { catalog = workspace.Concepts; }
        catch (Exception ex) when (IsExpected(ex)) { catalog = ConceptState.Empty; Status(ex.Message, error: true); }
#endif

        var candidates = new Dictionary<GraphTarget, (GraphNode Node, string?[] Search)>();
        var edges = new HashSet<GraphEdge>();
        void Add(GraphTarget target, string title, string detail, params string?[] search) =>
            candidates.Add(target, (new GraphNode(target, title, detail), [title, detail, .. search]));
        void Connect(GraphTarget from, GraphTarget to, GraphEdgeKind kind)
        {
            if (from == to || !candidates.ContainsKey(from) || !candidates.ContainsKey(to)) return;
            if (from.Kind > to.Kind || from.Kind == to.Kind && from.Id.CompareTo(to.Id) > 0) (from, to) = (to, from);
            edges.Add(new GraphEdge(from, to, kind));
        }
        void ConnectProject(GraphTarget target, Guid? project)
        {
            if (project is Guid key) Connect(target, new GraphTarget(GraphNodeKind.Project, key), GraphEdgeKind.Context);
        }

#if !MERCURY_FULL
        foreach (var recording in recordings)
        {
            try
            {
                if (ReadTranscript(recording.Id) is { } transcript)
                    Add(new(GraphNodeKind.Transcript, recording.Id), recording.Title, workspace.ProjectLabel(recording.ProjectId), transcript.Text);
            }
            catch (Exception error) when (IsExpected(error)) { Status(error.Message, error: true); }
        }
#endif
        foreach (var file in notes) Add(new(GraphNodeKind.Note, file.Info.Id), file.Info.Title, Place(file.Info),
            Knowledge.DocumentText(file), string.Join(" ", file.Info.Tags));
        foreach (var project in workspace.Projects.Values.Where(project => !workspace.ProjectIsTrashed(project.Id) &&
                     (center is not null || !project.Archived)))
            Add(new(GraphNodeKind.Project, project.Id), project.Name, "Workspace project", project.Description);
        foreach (var recording in recordings) Add(new(GraphNodeKind.Recording, recording.Id), recording.Title, workspace.ProjectLabel(recording.ProjectId));
#if MERCURY_FULL
        foreach (var transcript in transcripts) Add(new(GraphNodeKind.Transcript, transcript.Source.Id),
            transcript.Title, workspace.ProjectLabel(transcript.Project), transcript.Text);
        foreach (var concept in catalog.Definitions) Add(new(GraphNodeKind.Concept, concept.Id), concept.Label,
            "Approved phrase", string.Join(" ", concept.Aliases));
#endif

        foreach (var file in notes)
        {
            var target = new GraphTarget(GraphNodeKind.Note, file.Info.Id);
            ConnectProject(target, file.Info.ProjectId);
            foreach (var to in LinksFor(file)) Connect(target, new GraphTarget(GraphNodeKind.Note, to), GraphEdgeKind.Note);
            if (!Knowledge.Chunks(file).Any(chunk => chunk.Contains("audio:", StringComparison.OrdinalIgnoreCase))) continue;
            foreach (var to in Knowledge.Links(file).Select(link => Knowledge.LinkId(link.Url, "audio")).OfType<Guid>())
                Connect(target, new GraphTarget(GraphNodeKind.Recording, to), GraphEdgeKind.Context);
        }
        foreach (var recording in recordings)
        {
            var target = new GraphTarget(GraphNodeKind.Recording, recording.Id);
            ConnectProject(target, recording.ProjectId);
            foreach (var note in recording.NoteIds) Connect(target, new GraphTarget(GraphNodeKind.Note, note), GraphEdgeKind.Context);
            Connect(target, new GraphTarget(GraphNodeKind.Transcript, recording.Id), GraphEdgeKind.Context);
        }

#if MERCURY_FULL
        var sourceDocuments = notes.Select(NoteConceptDocument).Concat(transcripts).ToArray();
        foreach (var link in ConceptConnections(catalog, sourceDocuments, GraphSuggested.IsChecked == true))
            Connect(new GraphTarget(link.Source.Transcript ? GraphNodeKind.Transcript : GraphNodeKind.Note, link.Source.Id),
                new GraphTarget(GraphNodeKind.Concept, link.Concept), link.Kind switch
                {
                    ConceptConnectionKind.Confirmed => GraphEdgeKind.Confirmed,
                    ConceptConnectionKind.Related => GraphEdgeKind.Related,
                    ConceptConnectionKind.Exact => GraphEdgeKind.Exact,
                    _ => GraphEdgeKind.Suggested
                });
#endif

        HashSet<GraphTarget>? neighborhood = null;
        if (center is not null)
        {
            var focus = new GraphTarget(GraphNodeKind.Note, center.Info.Id);
            var adjacency = edges.SelectMany(edge => new[] { (Target: edge.From, Other: edge.To), (Target: edge.To, Other: edge.From) })
                .ToLookup(item => item.Target, item => item.Other);
            neighborhood = adjacency[focus].Append(focus).ToHashSet();
            foreach (var bridge in adjacency[focus].Where(target => target.Kind is GraphNodeKind.Concept or GraphNodeKind.Recording))
                neighborhood.UnionWith(adjacency[bridge]);
        }
        var visible = candidates.Where(item => (neighborhood is null || neighborhood.Contains(item.Key)) &&
            Knowledge.Matches(query, item.Value.Search)).Select(item => item.Key).ToHashSet();
        var links = edges.Where(edge => visible.Contains(edge.From) && visible.Contains(edge.To))
            .OrderBy(edge => edge.From.Kind).ThenBy(edge => edge.From.Id).ThenBy(edge => edge.To.Kind).ThenBy(edge => edge.To.Id)
            .ThenBy(edge => edge.Kind).ToArray();
        if (GraphOrphans.IsChecked == false) visible = links.SelectMany(edge => new[] { edge.From, edge.To }).ToHashSet();
        var nodes = visible.Select(target => candidates[target].Node).OrderBy(node => node.Target.Kind)
            .ThenBy(node => node.Title, StringComparer.CurrentCultureIgnoreCase).ThenBy(node => node.Target.Id).ToArray();
        graphPane?.ShowGraph(nodes, links, NavigateGraph);
        GraphSummary.Text = string.Join(" · ", nodes.GroupBy(node => node.Target.Kind).Select(group =>
            Count(group.Count(), group.Key.ToString().ToLowerInvariant())).Append(Count(links.Length, "link")));
        GraphEmpty.Text = nodes.Length == 0 ? "No items match this graph." : "";

        static string Count(int count, string noun) => $"{count:N0} {noun}{(count == 1 ? "" : "s")}";
    }

    private void NavigateGraph(GraphTarget target)
    {
        switch (target.Kind)
        {
            case GraphNodeKind.Note: OpenDocument(new Document(target.Id, false)); break;
            case GraphNodeKind.Recording: OpenDocument(new Document(target.Id, true)); break;
#if MERCURY_FULL
            case GraphNodeKind.Transcript: OpenConceptSource(new ConceptSource(target.Id, true)); break;
#else
            case GraphNodeKind.Transcript: OpenRecordingTranscript(target.Id); break;
#endif
            case GraphNodeKind.Project: NavigateScope(Scope.Project, target.Id); break;
#if MERCURY_FULL
            case GraphNodeKind.Concept: ShowConceptDetails(target.Id); break;
#endif
        }
    }
}
