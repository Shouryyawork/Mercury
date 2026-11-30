using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Foldwell.Storage;
using Foldwell.Views;
using Microsoft.Win32;

namespace Foldwell;

public partial class MainWindow
{
    private sealed record EntryRow(Guid Id, bool Audio, string Title, string Detail, string Place, string Date, string Day, Brush Tint, bool Project = false);
    private enum SidebarKind { Project, Folder, Note }
    private readonly Dictionary<(SidebarKind Kind, Guid Id), Button> sidebarRows = new();
    private Button? addProjectRow;
    private readonly Dictionary<Guid, (NoteFile File, int Revision, HashSet<Guid> Links)> linkCache = new();
    private LibraryView view;
    private bool showingAudio;
    private bool searchAcrossLibrary = true;
    private bool hasSearchQuery;
    private bool refreshingLibrary;
    private static readonly (string Key, string Label, Color Light, Color Dark)[] ProjectColors =
    [
        ("sage", "Sage", Color.FromRgb(90, 121, 100), Color.FromRgb(151, 180, 158)),
        ("clay", "Clay", Color.FromRgb(147, 92, 70), Color.FromRgb(213, 155, 134)),
        ("stone", "Stone", Color.FromRgb(101, 109, 115), Color.FromRgb(167, 184, 192)),
        ("ochre", "Ochre", Color.FromRgb(132, 106, 58), Color.FromRgb(201, 176, 122))
    ];

    private void ScopeClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { CommandParameter: string name } && Enum.TryParse<Scope>(name, out var next))
            NavigateScope(next);
    }

    private void NavigateScope(Scope next, Guid? project = null, Guid? folder = null)
    {
        if (!ShowLibrary(refresh: false, rememberLocation: false))
            return;
        refreshingLibrary = true;
        scope = next;
        selectedProject = project;
        selectedFolder = folder;
        showingAudio = next == Scope.History;
        searchAcrossLibrary = true;
        SearchBox.Clear();
        FilterRow.Visibility = showingAudio ? Visibility.Visible : Visibility.Collapsed;
        TagFilter.ItemsSource = null;
        DateFilter.SelectedIndex = 0;
        refreshingLibrary = false;
        RebuildTree();
        RefreshLibrary();
        RefreshNoteComposeTools();
        RememberLocation();
    }

    private void RebuildTree()
    {
        var projectButtons = new List<Button>();
        var inboxButtons = new List<Button>();
        var projects = workspace.Projects.Values
            .Where(project => !workspace.ProjectIsTrashed(project.Id) && (!project.Archived || scope == Scope.Archive || selectedProject == project.Id))
            .OrderBy(project => project.Archived).ThenByDescending(project => project.Favorite)
            .ThenBy(project => project.Name, StringComparer.CurrentCultureIgnoreCase);
        foreach (var project in projects)
        {
            var id = project.Id;
            projectButtons.Add(TreeButton(SidebarKind.Project, id, project.Archived ? project.Name + " (archived)" : project.Name, 0,
                ColorFor(id), "FolderGlyph"));
            if (selectedProject == id) AddTreeContents(projectButtons, id, null, 1, new HashSet<Guid>());
        }
        if (projectButtons.Count == 0)
        {
            if (addProjectRow is null)
            {
                addProjectRow = new Button { Content = "Add a project" };
                addProjectRow.SetResourceReference(StyleProperty, "Nav");
                addProjectRow.SetResourceReference(ForegroundProperty, "Muted");
                addProjectRow.Click += NewProjectClick;
            }
            projectButtons.Add(addProjectRow);
        }
        if (selectedProject is null && scope is Scope.All or Scope.Inbox or Scope.Folder)
            AddTreeContents(inboxButtons, null, null, 0, new HashSet<Guid>());
        InboxSection.Visibility = VisibleWhen(inboxButtons.Count > 0);
        ReconcileTree(ProjectTree, projectButtons);
        ReconcileTree(InboxTree, inboxButtons);
        var visible = projectButtons.Concat(inboxButtons).ToHashSet();
        foreach (var key in sidebarRows.Keys.Where(key => !visible.Contains(sidebarRows[key])).ToArray())
            sidebarRows.Remove(key);
        UpdateSidebarSelection();
    }

    private static void ReconcileTree(Panel panel, List<Button> rows)
    {
        var desired = rows.ToHashSet();
        for (var i = panel.Children.Count - 1; i >= 0; i--)
            if (panel.Children[i] is Button button && !desired.Contains(button)) panel.Children.RemoveAt(i);
        for (var i = 0; i < rows.Count; i++)
        {
            if (i < panel.Children.Count && panel.Children[i] == rows[i]) continue;
            if (rows[i].Parent is Panel previous) previous.Children.Remove(rows[i]);
            panel.Children.Insert(i, rows[i]);
        }
    }

    private void UpdateSidebarSelection()
    {
        var librarySelected = document is null && !graphActive;
        foreach (var (button, value) in new[] { (AllNav, Scope.All), (InboxNav, Scope.Inbox), (FavoritesNav, Scope.Favorites),
                     (ArchiveAudioNav, Scope.History), (ArchiveNav, Scope.Archive), (TrashNav, Scope.Trash) })
            Mark(button, librarySelected && scope == value);
        Mark(GraphNav, graphActive);
        foreach (var (key, row) in sidebarRows)
            Mark(row, key.Kind switch
            {
                SidebarKind.Note => document is { Audio: false } note && note.Id == key.Id,
                SidebarKind.Folder => librarySelected && selectedFolder == key.Id,
                _ => librarySelected && scope == Scope.Project && selectedProject == key.Id
            });
    }

    private void NavigationSectionChanged(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        if (sender == ProjectsToggle && ProjectsToggle.IsChecked == true) Motion.Reveal(ProjectTree);
        if (sender == InboxSection && InboxSection.IsExpanded) Motion.Reveal(InboxTree);
    }

    private void AddTreeContents(List<Button> rows, Guid? project, Guid? parent, int level, HashSet<Guid> visited)
    {
        var folders = workspace.Folders.Values.Where(folder => folder.ProjectId == project && folder.ParentId == parent)
            .OrderBy(folder => folder.Name, StringComparer.CurrentCultureIgnoreCase);
        foreach (var folder in folders)
        {
            if (!visited.Add(folder.Id))
                continue;
            rows.Add(TreeButton(SidebarKind.Folder, folder.Id, folder.Name, level, ColorFor(project), "FolderGlyph"));
            if (selectedFolder is Guid selection && workspace.InFolder(selection, folder.Id))
                AddTreeContents(rows, project, folder.Id, level + 1, visited);
        }
        foreach (var note in workspace.Notes.Values.Where(note => note.Info.ProjectId == project && note.Info.FolderId == parent &&
                     note.Info.State == EntryState.Active).OrderBy(note => note.Info.Title, StringComparer.CurrentCultureIgnoreCase))
        {
            rows.Add(TreeButton(SidebarKind.Note, note.Info.Id, note.Info.Title, level, ColorFor(project), "FoldMark"));
        }
    }

    private Button TreeButton(SidebarKind kind, Guid id, string title, int depth, Brush tint, string glyph)
    {
        if (!sidebarRows.TryGetValue((kind, id), out var button))
        {
            var line = new DockPanel();
            var icon = new Path
            {
                Data = (Geometry)FindResource(glyph), StrokeThickness = 1.2, StrokeLineJoin = PenLineJoin.Round,
                Width = 13, Height = 13, Stretch = Stretch.Uniform, Margin = new Thickness(0, 0, 8, 0)
            };
            DockPanel.SetDock(icon, Dock.Left);
            line.Children.Add(icon);
            line.Children.Add(new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            button = new Button { Content = line, MinHeight = 30, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            button.SetResourceReference(StyleProperty, "Nav");
            if (kind == SidebarKind.Project)
            {
                button.Click += (_, _) => NavigateScope(Scope.Project, id);
                AttachContextMenu(button, () => ProjectCommands(id));
            }
            else if (kind == SidebarKind.Folder)
                button.Click += (_, _) => NavigateScope(Scope.Folder, workspace.Folders.GetValueOrDefault(id)?.ProjectId, id);
            else
            {
                button.Click += (_, _) => OpenDocument(new Document(id, false));
                AttachContextMenu(button, () => NoteCommands(id));
            }
            sidebarRows.Add((kind, id), button);
        }
        var children = ((DockPanel)button.Content).Children;
        ((Path)children[0]).Stroke = tint;
        var label = (TextBlock)children[1];
        if (label.Text != title)
        {
            label.Text = title;
            button.ToolTip = title;
            AutomationProperties.SetName(button, title);
        }
        button.Padding = new Thickness(10 + Math.Min(depth, 6) * 13, 3, 6, 3);
        return button;
    }

    private void SearchClick(object sender, RoutedEventArgs e) => BeginSearch();

    private void BeginSearch()
    {
        if (!LibraryPane.IsVisible) NavigateScope(Scope.All);
        if (!LibraryPane.IsVisible) return;
        if (overlay != Overlay.None) CloseOverlay();
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!ready) return;
        var typed = !string.IsNullOrWhiteSpace(SearchBox.Text);
        SearchHint.Visibility = VisibleWhen(!typed);
        ClearSearchButton.Visibility = VisibleWhen(typed);
        if (typed && !hasSearchQuery) searchAcrossLibrary = true;
        hasSearchQuery = typed;
        if (refreshingLibrary) return;
        searchTimer.Stop();
        searchTimer.Start();
    }

    private void ClearSearchClick(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
        RefreshLibrary();
    }

    private void FiltersClick(object sender, RoutedEventArgs e)
    {
        FilterRow.Visibility = FilterRow.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    private void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (ready && !refreshingLibrary)
            RefreshLibrary();
    }

    private void NotesTabClick(object sender, RoutedEventArgs e)
    {
        searchAcrossLibrary = false;
        showingAudio = false;
        RefreshLibrary();
    }

    private void RecordingsTabClick(object sender, RoutedEventArgs e)
    {
        searchAcrossLibrary = false;
        showingAudio = true;
        FilterRow.Visibility = Visibility.Visible;
        RefreshLibrary();
    }

    private void AllSearchTabClick(object sender, RoutedEventArgs e)
    {
        searchAcrossLibrary = true;
        RefreshLibrary();
    }

    private void RibbonGraphClick(object sender, RoutedEventArgs e)
        => OpenGraph();

    private void ViewClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { CommandParameter: string name } || !Enum.TryParse<LibraryView>(name, out var next)) return;
        if (collectionBesideDocument && next == LibraryView.Grid && !ShowLibrary(refresh: false)) return;
        ChangeView(next);
    }

    private void ChangeView(LibraryView next)
    {
        view = next;
        Remember(preferences with { View = view });
        RefreshLibrary();
    }

    private Guid? TargetProject => scope is Scope.Project or Scope.Folder && !workspace.ProjectIsArchived(selectedProject) && !workspace.ProjectIsTrashed(selectedProject)
        ? selectedProject : null;
    private Guid? TargetFolder => scope == Scope.Folder && !workspace.ProjectIsArchived(selectedProject) && !workspace.ProjectIsTrashed(selectedProject) ? selectedFolder : null;

    private bool VisibleEntry(Guid? project, EntryState state)
    {
        if (workspace.ProjectIsTrashed(project)) return false;
        var archived = workspace.ProjectIsArchived(project);
        return scope switch
        {
            Scope.Trash => state == EntryState.Trash,
            Scope.Archive => state == EntryState.Archived || state == EntryState.Active && archived,
            Scope.Project or Scope.Folder => project == selectedProject && state == EntryState.Active,
            Scope.Inbox => project is null && state == EntryState.Active,
            _ => state == EntryState.Active && !archived
        };
    }

    private bool NoteVisible(Note note) => VisibleEntry(note.ProjectId, note.State) &&
        (scope != Scope.Favorites || note.Favorite) &&
        (scope != Scope.Folder || selectedFolder is Guid folder && workspace.InFolder(note.FolderId, folder));

    private bool RecordingInDateRange(Recording entry)
    {
        var day = entry.Created.LocalDateTime.Date;
        var today = DateTime.Today;
        return DateFilter.SelectedIndex switch
        {
            1 => day == today,
            2 => day >= today.AddDays(-6) && day <= today,
            3 => day >= today.AddDays(-29) && day <= today,
            4 => (DateFrom.SelectedDate is null || day >= DateFrom.SelectedDate.Value.Date) &&
                 (DateTo.SelectedDate is null || day <= DateTo.SelectedDate.Value.Date),
            _ => true
        };
    }

    private string WorkspaceSectionTitle => scope switch
    {
        Scope.Project => selectedProject is Guid project ? workspace.Projects.GetValueOrDefault(project)?.Name ?? "Project" : "Project",
        Scope.Folder => selectedFolder is Guid folder ? workspace.Folders.GetValueOrDefault(folder)?.Name ?? "Folder" : "Folder",
        Scope.History => "Recordings",
        Scope.All => "All notes",
        _ => scope.ToString()
    };

    private void RefreshLibrary()
    {
        if (!ready || refreshingLibrary || LibraryPane.Visibility != Visibility.Visible)
            return;
        refreshingLibrary = true;
        try
        {
            var project = selectedProject is Guid id ? workspace.Projects.GetValueOrDefault(id) : null;
            LibraryTitle.Text = WorkspaceSectionTitle;
            UpdateWorkspaceLocation();
#if MERCURY_FULL
            ProjectAssistantButton.Visibility = VisibleWhen(!collectionBesideDocument && scope is (Scope.Project or Scope.Folder) && project is not null);
#endif
            LibraryDescription.Text = scope switch
            {
                Scope.All => "",
                Scope.Inbox => "Notes and recordings outside a project.",
                Scope.Favorites => "Notes and projects marked as favorites.",
                Scope.History => "Saved recordings by date. Filter to revisit a week or month.",
                Scope.Trash => "Right-click an item to restore it or delete it permanently.",
                Scope.Archive => "Archived notes and the contents of archived projects.",
                Scope.Folder => selectedFolder is Guid folder ? workspace.FolderLabel(folder) : "",
                Scope.Project => project?.Description is { Length: > 0 } description ? description : "Notes, folders and recordings in this project.",
                _ => ""
            };
            LibraryDescription.Visibility = VisibleWhen(!collectionBesideDocument && LibraryDescription.Text.Length > 0 && ActualHeight / UiScale >= 475);
            if (scope == Scope.Favorites) showingAudio = false;
            if (scope == Scope.History) showingAudio = true;
            RefreshRecordingActions();
            var query = SearchBox.Text.Trim();
            var searchLibrary = scope == Scope.All && query.Length != 0;
            var mixedSearch = searchLibrary && searchAcrossLibrary;
            var trash = scope == Scope.Trash;
            var singleList = mixedSearch || trash;
            SearchHint.Text = scope switch
            {
                Scope.Trash => "Search Trash",
                Scope.History => "Search recordings",
                Scope.Favorites => "Search favorites",
                _ => "Search notes and recordings"
            };
            AllSearchTab.Visibility = VisibleWhen(searchLibrary);
            NotesTab.Visibility = VisibleWhen(scope is not (Scope.History or Scope.Trash));
            RecordingsTab.Visibility = VisibleWhen(scope is not (Scope.Favorites or Scope.Folder or Scope.History or Scope.Trash));
            ViewButtons.Visibility = TagFilter.Visibility = SortFilter.Visibility = VisibleWhen(!singleList && !showingAudio);
            FilterButton.Visibility = VisibleWhen(!singleList);
            DateFilter.Visibility = VisibleWhen(!singleList && showingAudio);
            CustomDateRow.Visibility = VisibleWhen(!singleList && showingAudio && DateFilter.SelectedIndex == 4);
            Mark(AllSearchTab, mixedSearch);
            Mark(NotesTab, !mixedSearch && !showingAudio);
            Mark(RecordingsTab, !mixedSearch && showingAudio);
            Mark(GridViewButton, !collectionBesideDocument && view == LibraryView.Grid);
            Mark(ListViewButton, collectionBesideDocument || view == LibraryView.List);

            var filter = (TagFilter.SelectedItem as Choice<string?>)?.Value;
            EntryRow[] rows = singleList
                ? [.. ProjectRows(query), .. NoteRows(query, null), .. RecordingRows(query, applyDate: false)]
                : showingAudio ? RecordingRows(query) : [.. ProjectRows(query), .. NoteRows(query, filter)];
            if (singleList)
                rows = rows.Select(row => row with { Detail = (row.Project ? "Project" : row.Audio ? "Recording" : "Note") + " · " + row.Detail }).ToArray();
            var filtersActive = showingAudio ? DateFilter.SelectedIndex > 0 : TagFilter.SelectedIndex > 0 || SortFilter.SelectedIndex > 0;
            LibraryFiltersLabel.Text = filtersActive ? "Filters •" : "Filters";
            FilterButton.ToolTip = filtersActive ? "Filters active" : "Filters";
            AutomationProperties.SetItemStatus(FilterButton, filtersActive ? "Active" : "");
            Mark(FilterButton, filtersActive);
            if (filtersActive) FilterButton.SetResourceReference(BackgroundProperty, "Selected");
            else FilterButton.ClearValue(BackgroundProperty);
            ResultSummary.Text = singleList || rows.Any(row => row.Project) ? $"{rows.Length:N0} {(rows.Length == 1 ? "item" : "items")}" :
                showingAudio ? RecordingSummary(rows) :
                $"{rows.Length:N0} {(rows.Length == 1 ? "note" : "notes")}";
            EmptyLibrary.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            var list = collectionBesideDocument || singleList || showingAudio || view == LibraryView.List;
            EntryList.Visibility = VisibleWhen(rows.Length > 0 && list);
            CardScroll.Visibility = VisibleWhen(rows.Length > 0 && !list);

            if (EmptyLibrary.Visibility == Visibility.Visible)
                UpdateEmptyState(query.Length != 0 || (showingAudio ? DateFilter.SelectedIndex > 0 : TagFilter.SelectedIndex > 0));
            if (EntryList.Visibility == Visibility.Visible)
            {
                SetListRows(rows, showingAudio && !singleList);
                SelectCurrentEntry();
            }
            if (CardScroll.Visibility == Visibility.Visible)
            {
                NoteCards.ItemsSource = rows;
                ResizeCards();
            }
        }
        finally { refreshingLibrary = false; }
    }

    private EntryRow[] NoteRows(string query, string? filter)
    {
        var scoped = workspace.Notes.Values.Where(note => NoteVisible(note.Info)).ToArray();
        var tags = scoped.SelectMany(note => note.Info.Tags).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.CurrentCultureIgnoreCase).Select(tag => new Choice<string?>(tag, tag))
            .Prepend(new Choice<string?>(null, "All tags")).ToArray();
        TagFilter.ItemsSource = tags;
        TagFilter.SelectedIndex = Math.Max(0, Array.FindIndex(tags, tag => string.Equals(tag.Value, filter, StringComparison.OrdinalIgnoreCase)));
        var tagFilter = TagFilter.SelectedIndex > 0 ? filter : null;
        var filtered = scoped.Where(note => (tagFilter is null || note.Info.Tags.Contains(tagFilter, StringComparer.OrdinalIgnoreCase)) &&
            (query.Length == 0 || Knowledge.Matches(query,
                [note.Info.Title, .. Knowledge.Chunks(note), string.Join(" ", note.Info.Tags), Place(note.Info)])));
        var ordered = filtered.OrderByDescending(note => note.Info.Pinned);
        return (SortFilter.SelectedIndex switch
        {
            1 => ordered.ThenBy(note => note.Info.Title, StringComparer.CurrentCultureIgnoreCase),
            2 => ordered.ThenByDescending(note => note.Info.Created),
            _ => ordered.ThenByDescending(note => note.Info.Modified)
        }).Select(note =>
        {
            var info = note.Info;
            var place = Place(info);
            var flags = (info.Pinned ? "  ·  Pinned" : "") + (info.Favorite ? "  ·  Favorite" : "");
            var detail = Knowledge.Chunks(note).Select(Knowledge.Excerpt).FirstOrDefault(excerpt => excerpt.Length > 0) ?? "Empty note";
            return new EntryRow(info.Id, false, info.Title, detail, place + flags, info.Modified.LocalDateTime.ToString("MMM d, yyyy"), "", ColorFor(info.ProjectId));
        }).ToArray();
    }

    private EntryRow[] RecordingRows(string query, bool applyDate = true) => workspace.Recordings.Values
        .Where(recording => VisibleEntry(recording.ProjectId, recording.State) && (!applyDate || RecordingInDateRange(recording)) &&
            Knowledge.Matches(query, recording.Title, workspace.ProjectLabel(recording.ProjectId),
                recording.Created.LocalDateTime.ToString("D"), string.Join(" ", recording.NoteIds.Select(id => workspace.Notes.GetValueOrDefault(id)?.Info.Title))))
        .OrderByDescending(recording => recording.Created)
        .Select(recording => new EntryRow(recording.Id, true, recording.Title,
            $"{workspace.ProjectLabel(recording.ProjectId)}  ·  {Duration(recording.Duration)}" + (recording.Recovered ? "  ·  Recovered" : ""),
            workspace.ProjectLabel(recording.ProjectId), recording.Created.LocalDateTime.ToString("HH':'mm"),
            recording.Created.LocalDateTime.ToString("dddd, MMMM d, yyyy"), ColorFor(recording.ProjectId))).ToArray();

    private IEnumerable<EntryRow> ProjectRows(string query)
    {
        if (scope is not (Scope.Trash or Scope.Favorites or Scope.Archive)) yield break;
        foreach (var project in workspace.Projects.Values.OrderBy(project => project.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var trashed = workspace.ProjectIsTrashed(project.Id);
            var visible = scope switch
            {
                Scope.Trash => trashed,
                Scope.Favorites => !trashed && !project.Archived && project.Favorite,
                _ => !trashed && project.Archived
            };
            if (!visible || !Knowledge.Matches(query, project.Name, project.Description)) continue;
            var detail = trashed ? "Restore to access its contents" : project.Description;
            if (string.IsNullOrWhiteSpace(detail)) detail = "Project files";
            yield return new EntryRow(project.Id, false, project.Name, detail, "Project",
                project.TrashedAt?.LocalDateTime.ToString("MMM d, yyyy") ?? "", "", ColorFor(project.Id), Project: true);
        }
    }

    private string RecordingSummary(EntryRow[] rows)
    {
        var seconds = rows.Sum(row => workspace.Recordings[row.Id].Duration.TotalSeconds);
        return $"{rows.Length:N0} {(rows.Length == 1 ? "recording" : "recordings")}  ·  {Duration(TimeSpan.FromSeconds(seconds))} total";
    }

    private void SetListRows(EntryRow[] rows, bool groupByDay)
    {
        EntryList.GroupStyle.Clear();
        var collection = new ListCollectionView(rows);
        if (groupByDay)
        {
            var heading = new FrameworkElementFactory(typeof(TextBlock));
            heading.SetValue(TextBlock.MarginProperty, new Thickness(11, 12, 0, 2));
            heading.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
            heading.SetBinding(TextBlock.TextProperty, new Binding("Name"));
            var style = new GroupStyle { HeaderTemplate = new DataTemplate { VisualTree = heading } };
            collection.GroupDescriptions.Add(new PropertyGroupDescription(nameof(EntryRow.Day)));
            EntryList.GroupStyle.Add(style);
            VirtualizingPanel.SetIsVirtualizingWhenGrouping(EntryList, true);
        }
        EntryList.ItemsSource = collection;
    }

    private void UpdateEmptyState(bool filtered)
    {
        (EmptyTitle.Text, EmptyMessage.Text, EmptyAction.Content) = filtered
            ? ("No matches", "Clear the search and filters to see all items in this view.", "Clear filters")
            : scope switch
            {
                Scope.Favorites => ("No favorites yet", "Right-click a note or project to add it to Favorites.", ""),
                Scope.Trash => ("Trash is empty", "Deleted notes, recordings, and projects will appear here.", ""),
                Scope.Archive => ("Archive is empty", "Archived notes and projects will appear here.", ""),
                _ when showingAudio => ("No recordings yet", "Record inside a note or use Quick recording in the title bar.", ""),
                _ => ("No notes yet", "Create a note or bring in an existing Markdown file.", "Import Markdown")
            };
        EmptyAction.Visibility = string.IsNullOrEmpty(EmptyAction.Content?.ToString()) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void EmptyActionClick(object sender, RoutedEventArgs e)
    {
        switch (EmptyAction.Content?.ToString())
        {
            case "Import Markdown": ImportMarkdown(); break;
            case "Clear filters":
                refreshingLibrary = true;
                SearchBox.Clear();
                TagFilter.SelectedIndex = 0;
                DateFilter.SelectedIndex = 0;
                refreshingLibrary = false;
                RefreshLibrary();
                break;
        }
    }

    private void ResizeCards()
    {
        if (NoteCards is null || CardScroll.Visibility != Visibility.Visible)
            return;
        var grid = FindVisual<UniformGrid>(NoteCards);
        if (grid is not null)
            grid.Columns = Math.Clamp((int)((LibraryPane.ActualWidth - 15) / 214), 1, 5);
    }

    private static T? FindVisual<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found)
                return found;
            if (FindVisual<T>(child) is { } nested)
                return nested;
        }
        return null;
    }

    private void CardClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { CommandParameter: EntryRow row } button)
            OpenRow(row, button);
    }

    private void CardLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: null } button)
            AttachContextMenu(button, () => button.CommandParameter is EntryRow row ? EntryCommands(row) : []);
    }

    private void EntryContainerLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is ListBoxItem { ContextMenu: null } item)
            AttachContextMenu(item, () => item.DataContext is EntryRow row ? EntryCommands(row) : []);
    }

    private void EntryClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(EntryList, source) is ListBoxItem { DataContext: EntryRow row } item)
            OpenRow(row, item);
    }

    private void SelectCurrentEntry()
    {
        if (document is not { } entry || EntryList.Visibility != Visibility.Visible) return;
        EntryList.SelectedItem = EntryList.Items.OfType<EntryRow>()
            .FirstOrDefault(row => !row.Project && row.Id == entry.Id && row.Audio == entry.Audio);
    }

    private void EntriesKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            OpenSelectedRow();
            e.Handled = true;
        }
    }

    private void OpenSelectedRow()
    {
        if (EntryList.SelectedItem is EntryRow row)
            OpenRow(row, (FrameworkElement?)EntryList.ItemContainerGenerator.ContainerFromItem(row) ?? EntryList);
    }

    private void OpenRow(EntryRow row, FrameworkElement anchor)
    {
        if (!row.Project) OpenDocument(new Document(row.Id, row.Audio));
        else if (workspace.ProjectIsTrashed(row.Id)) Menu(anchor, ProjectCommands(row.Id));
        else NavigateScope(Scope.Project, row.Id);
    }

    private string Place(Note note) => note.FolderId is Guid folder ?
        $"{workspace.ProjectLabel(note.ProjectId)} / {workspace.FolderLabel(folder)}" : workspace.ProjectLabel(note.ProjectId);

    private HashSet<Guid> LinksFor(NoteFile file)
    {
        if (!linkCache.TryGetValue(file.Info.Id, out var cached) || cached.Revision != workspace.LinkRevision ||
            !ReferenceEquals(cached.File, file))
            linkCache[file.Info.Id] = cached = (file, workspace.LinkRevision, workspace.LinkedNotes(file));
        return cached.Links;
    }

    private void LibraryActionsClick(object sender, RoutedEventArgs e)
    {
        var actions = new List<(string, Action)>();
        if (NewRecordingButton.IsVisible && !ImportRecordingButton.IsVisible && !busy && capture is null)
            actions.Add(("Import audio…", () => _ = PickRecordingAsync()));
        if (scope is not (Scope.Trash or Scope.Archive or Scope.History) && !workspace.ProjectIsArchived(selectedProject))
        {
            actions.Add(("Import Markdown files", ImportMarkdown));
            if (scope is Scope.All or Scope.Inbox or Scope.Project or Scope.Folder)
                actions.Add(("New folder", () => EditFolder(null)));
        }
        if (selectedProject is Guid project)
            actions.AddRange(ProjectCommands(project, includeOpen: false));
        if (selectedFolder is Guid folder)
        {
            actions.Add(("Rename folder", () => EditFolder(workspace.Folders[folder])));
            actions.Add(("Remove empty folder", () => RemoveFolder(folder)));
        }
        actions.Add(("Manage workspace tags", ManageTags));
        actions.Add(("Export workspace Markdown", ExportAllNotes));
        Menu(LibraryActionsButton, actions.ToArray());
    }

    private void ImportMarkdown() => Run(() =>
    {
        var picker = new OpenFileDialog { Title = "Import Markdown", Filter = "Markdown and text|*.md;*.markdown;*.txt", Multiselect = true };
        if (picker.ShowDialog(this) != true)
            return;
        var entries = Knowledge.Import(workspace, picker.FileNames, TargetProject, TargetFolder);
        RebuildTree();
        RefreshLibrary();
        Status($"Imported {entries.Length:N0} {(entries.Length == 1 ? "note" : "notes")}.");
    }, "Import Markdown");

    private void NewProjectClick(object sender, RoutedEventArgs e) => EditProject(null);

    private void EditProject(Project? existing, Action<Project>? afterSave = null) => Run(() =>
    {
        if (!TrySaveNote(showDialog: true))
            return;
        var dialog = new LocalDialog(this, existing is null ? "New project" : "Edit project");
        var name = new TextBox { Text = existing?.Name ?? "", MaxLength = 160 };
        var description = new TextBox { Text = existing?.Description ?? "", MaxLength = 800, AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap, MinHeight = 70, VerticalContentAlignment = VerticalAlignment.Top };
        var color = new ComboBox { ItemsSource = ProjectColors.Select(item => new Choice<string>(item.Key, item.Label)).ToArray(), DisplayMemberPath = "Label" };
        color.SelectedIndex = Math.Max(0, Array.FindIndex(ProjectColors, item => item.Key == existing?.Color));
        dialog.Add(name, "Name");
        dialog.Add(description, "Description");
        dialog.Add(color, "Color");
        dialog.Buttons(existing is null ? "Create project" : "Save project", () => !string.IsNullOrWhiteSpace(name.Text));
        dialog.FocusOn(name);
        if (dialog.ShowDialog() != true)
            return;
        var entry = existing ?? new Project(Guid.NewGuid(), "", "", "sage", false);
        var project = workspace.SaveProject(entry with { Name = name.Text, Description = description.Text, Color = ((Choice<string>)color.SelectedItem).Value });
        if (afterSave is null) NavigateScope(Scope.Project, project.Id);
        else afterSave(project);
        Status(existing is null ? "Project created." : "Project updated.");
    }, "Save project");

    private void ArchiveProject(Guid id) => Run(() =>
    {
        var entry = workspace.Projects[id];
        workspace.SaveProject(entry with { Archived = !entry.Archived });
        NavigateScope(entry.Archived ? Scope.Project : Scope.Archive, entry.Archived ? id : null);
        Status(entry.Archived ? "Project restored." : "Project archived.");
    }, "Update project");

    private void EditFolder(Folder? existing) => Run(() =>
    {
        var title = TextPrompt(existing is null ? "New folder" : "Rename folder", "Folder name", existing?.Name);
        if (title is null)
            return;
        var folder = workspace.SaveFolder(existing is null ? new Folder(Guid.NewGuid(), TargetProject, TargetFolder, title)
            : existing with { Name = title });
        NavigateScope(Scope.Folder, folder.ProjectId, folder.Id);
        Status(existing is null ? "Folder created." : "Folder renamed.");
    }, "Save folder");

    private void RemoveFolder(Guid id) => Run(() =>
    {
        var folder = workspace.Folders[id];
        workspace.DeleteFolder(id);
        NavigateScope(folder.ParentId is not null ? Scope.Folder : folder.ProjectId is not null ? Scope.Project : Scope.Inbox,
            folder.ProjectId, folder.ParentId);
        Status("Folder removed.");
    }, "Remove folder");
}
