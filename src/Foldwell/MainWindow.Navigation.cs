using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace Foldwell;

public partial class MainWindow
{
    private const int NavigationHistoryLimit = 100;
    private readonly record struct Location(Document? Document = null, bool Graph = false, Guid? GraphCenter = null,
        Scope Scope = Scope.All, Guid? Project = null, Guid? Folder = null);
    private readonly List<Location> navigationHistory = [];
    private int navigationIndex = -1;
    private bool navigatingHistory;
    private IInputElement? menuCommandTarget;

    private Location CurrentLocation => graphActive ? new(Graph: true, GraphCenter: graphCenter)
        : document is { } entry ? new(Document: entry)
        : new(Scope: scope, Project: selectedProject, Folder: selectedFolder);

    private void RememberLocation()
    {
        UpdateWorkspaceLocation();
        if (navigatingHistory) return;
        var location = CurrentLocation;
        if (navigationIndex >= 0 && navigationHistory[navigationIndex] == location) return;
        navigationHistory.RemoveRange(navigationIndex + 1, navigationHistory.Count - navigationIndex - 1);
        navigationHistory.Add(location);
        if (navigationHistory.Count > NavigationHistoryLimit) navigationHistory.RemoveAt(0);
        navigationIndex = navigationHistory.Count - 1;
        UpdateNavigationButtons();
    }

    private bool CanVisit(Location location)
    {
        if (location.Graph)
            return Ui.Graph && (location.GraphCenter is not Guid id || workspace.Notes.ContainsKey(id));
        if (location.Document is { } entry)
            return entry.Audio
                ? workspace.Recordings.TryGetValue(entry.Id, out var audio) && !workspace.ProjectIsTrashed(audio.ProjectId)
                : workspace.Notes.TryGetValue(entry.Id, out var note) && !workspace.ProjectIsTrashed(note.Info.ProjectId);
        return (location.Project is not Guid project || workspace.Projects.ContainsKey(project) && !workspace.ProjectIsTrashed(project)) &&
               (location.Folder is not Guid folder || workspace.Folders.ContainsKey(folder));
    }

    private int HistoryIndex(int direction)
    {
        for (var i = navigationIndex + direction; i >= 0 && i < navigationHistory.Count; i += direction)
            if (CanVisit(navigationHistory[i])) return i;
        return -1;
    }

    private void UpdateNavigationButtons()
    {
        var available = !SettingsHost.IsVisible && separateSettings is null;
#if MERCURY_FULL
        available = available && !NoteAssistantHost.IsVisible;
#endif
        var back = available && HistoryIndex(-1) >= 0;
        var forward = available && HistoryIndex(1) >= 0;
        CaptionBackButton.IsEnabled = BackMenuItem.IsEnabled = back;
        CaptionForwardButton.IsEnabled = ForwardMenuItem.IsEnabled = forward;
        TitleToolbar.IsEnabled = available;
    }

    private void UpdateWorkspaceLocation()
    {
        var title = graphActive ? graphCenter is null ? "Graph" : "Local graph" : document is { Audio: true } ? "Recordings" : WorkspaceSectionTitle;
        var glyph = graphActive ? "GraphGlyph" : document is { Audio: true } ? "RecordingsGlyph" : scope switch
        {
            Scope.Inbox => "InboxGlyph",
            Scope.Favorites => "StarGlyph",
            Scope.History => "RecordingsGlyph",
            Scope.Archive => "ArchiveGlyph",
            Scope.Trash => "TrashGlyph",
            Scope.Project or Scope.Folder => "FolderGlyph",
            _ => "LibraryGlyph"
        };
        CompactWorkspaceGlyph.SetResourceReference(System.Windows.Shapes.Path.DataProperty, glyph);
        if (WorkspaceLocationText.Text == title) return;
        WorkspaceLocationText.Text = title;
        WorkspaceLocationButton.ToolTip = $"Workspace sections · {title}";
        AutomationProperties.SetName(WorkspaceLocationButton, $"Workspace sections · {title}");
    }

    private void WorkspaceLocationClick(object sender, RoutedEventArgs e)
    {
        var choices = new List<(string, Action)>
        {
            ("Library", () => NavigateScope(Scope.All)),
            ("Inbox", () => NavigateScope(Scope.Inbox)),
            ("Favorites", () => NavigateScope(Scope.Favorites)),
            ("Recordings", () => NavigateScope(Scope.History)),
#if MERCURY_FULL
            ("Ask Mercury", OpenDesktopAssistant),
            ("Note intelligence", OpenNoteAssistant),
#endif
            ("Archive", () => NavigateScope(Scope.Archive)),
            ("Trash", () => NavigateScope(Scope.Trash))
        };
        if (Ui.Graph) choices.Insert(3, ("Graph", () => OpenGraph()));
        HeaderMenu(WorkspaceLocationButton, choices.ToArray());
    }

    private void GoBackClick(object sender, RoutedEventArgs e) => NavigateHistory(-1);
    private void GoForwardClick(object sender, RoutedEventArgs e) => NavigateHistory(1);

    private void NavigateHistory(int direction)
    {
        var index = HistoryIndex(direction);
        if (index < 0 || busy || SettingsHost.IsVisible || separateSettings is not null) return;
        var location = navigationHistory[index];
        navigatingHistory = true;
        try
        {
            if (location.Graph) OpenGraph(location.GraphCenter);
            else if (location.Document is { } entry) OpenDocument(entry);
            else NavigateScope(location.Scope, location.Project, location.Folder);
            if (CurrentLocation == location) navigationIndex = index;
        }
        finally
        {
            navigatingHistory = false;
            UpdateNavigationButtons();
        }
    }

    private void DesktopEditCommandClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string name }) return;
        var command = DesktopCommand(name);
        var target = DesktopEditTarget;
        if (target is not null && command?.CanExecute(null, target) == true) command.Execute(null, target);
    }

    private IInputElement? DesktopEditTarget => menuCommandTarget is UIElement { IsVisible: true } ? menuCommandTarget :
        EditorPane.IsVisible && ReadViewer.Visibility != Visibility.Visible ? ActiveEditor : null;

    private static RoutedUICommand? DesktopCommand(string name) => name switch
    {
        "Undo" => ApplicationCommands.Undo,
        "Redo" => ApplicationCommands.Redo,
        "Cut" => ApplicationCommands.Cut,
        "Copy" => ApplicationCommands.Copy,
        "Paste" => ApplicationCommands.Paste,
        "SelectAll" => ApplicationCommands.SelectAll,
        _ => null
    };

    private void DesktopEditOpening(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menu) return;
        var target = DesktopEditTarget;
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            item.IsEnabled = target is not null && item.Tag is string name && DesktopCommand(name)?.CanExecute(null, target) == true;
        }
    }

    private void DesktopMenuFocusChanged(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (DesktopMenu.IsKeyboardFocusWithin) return;
        menuCommandTarget = e.OldFocus as System.Windows.Controls.Primitives.TextBoxBase;
    }

    private void AboutFoldwellClick(object sender, RoutedEventArgs e)
    {
        var version = typeof(MainWindow).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion;
        Views.LocalDialog.Notice(this, "About Mercury", $"Mercury {version}\n\nLocal notes, projects, a knowledge graph, and Ask Mercury.");
    }
}
