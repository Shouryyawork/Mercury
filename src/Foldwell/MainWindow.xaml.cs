using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Foldwell.Storage;

namespace Foldwell;

public partial class MainWindow : Window
{
    private enum Scope { All, Inbox, Favorites, History, Archive, Trash, Project, Folder }
    private enum Overlay { None, Files, Inspector }
    private sealed record Document(Guid Id, bool Audio);
    private sealed record Choice<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }

    private Workspace workspace;
    private Preferences preferences;
    private readonly bool isolated;
    private readonly List<Document> tabs = new();
    private readonly DispatcherTimer saveTimer;
    private readonly DispatcherTimer searchTimer;
    private readonly DispatcherTimer mediaTimer;
    private Scope scope = Scope.All;
    private Guid? selectedProject;
    private Guid? selectedFolder;
    private Document? document;
    private bool filesVisible = true;
    private bool inspectorVisible;
    private bool backlinksVisible;
    private bool ready;
    private bool busy;
    private Overlay overlay;
    private double filesWidth = 188;
    private bool collectionBesideDocument;
    private double inspectorWidth = 284;

    internal MainWindow(Workspace workspace, Preferences preferences, bool isolated
#if MERCURY_FULL
        , Func<OllamaTextProvider>? createTextProvider = null
#endif
        )
    {
        this.workspace = workspace;
        this.preferences = preferences;
        this.isolated = isolated;
#if MERCURY_FULL
        this.createTextProvider = createTextProvider;
#endif
        view = preferences.View == LibraryView.Graph ? LibraryView.Grid : preferences.View;
        saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        saveTimer.Tick += (_, _) => { saveTimer.Stop(); TrySaveNote(showDialog: false); };
        searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(190) };
        searchTimer.Tick += (_, _) => { searchTimer.Stop(); RefreshLibrary(); };
        mediaTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        mediaTimer.Tick += (_, _) => UpdatePlayer();
        InitializeComponent();
#if MERCURY_FULL
        WatchKnowledgeChanges();
#endif
        InitializeNoteMedia();
        InitializeSpatialEditor();
        InitializePlanEditor();
#if MERCURY_FULL
        InitializeConceptReview();
#endif
        InitializeWindowChrome();
        ready = true;
        SizeChanged += (_, _) => LayoutPanes();
        EditorPane.SizeChanged += (_, e) =>
        {
            if (!e.WidthChanged) return;
            ArrangeNoteToolbar();
            if (editorNote is not null) RefreshPlanToolbar();
        };
        SourceInitialized += (_, _) => SetTitleBarTheme();
        Closing += WindowClosing;
        Closed += (_, _) =>
        {
#if MERCURY_FULL
            StopKnowledgeWatch();
            aiJobs.Cancel();
#endif
            saveTimer.Stop();
            searchTimer.Stop();
            mediaTimer.Stop();
            CancelWaveformLoad();
            player.Dispose();
            workspace.Dispose();
            Remember(preferences);
        };
        PreviewKeyDown += Shortcut;
        LibraryPane.SizeChanged += (_, _) => ResizeCards();
        SortFilter.SelectedIndex = 0;
        DateFilter.SelectedIndex = 0;
        player.Volume = Bounded(preferences.Volume, .75, 0, 1);
        player.Stopped += (_, e) => Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!IsLoaded || player.Id is null) return;
            if (e.Exception is not null) Status($"Playback stopped. {e.Exception.Message}", error: true);
            UpdatePlayer();
        }));
        InitializeAppearance();
        LoadHotkeys();
        ResetWorkspaceUi();
        InitializeTrashCleanup();
        LayoutPanes();
    }

    private double WorkspaceWidth => ActualWidth / UiScale;
    private const double FilesOverlayThreshold = 690;
    private const double InspectorOverlayThreshold = 1020;
    private bool FilesUseOverlay => WorkspaceWidth is > 0 and < FilesOverlayThreshold;
    private bool InspectorUsesOverlay => WorkspaceWidth is > 0 and < InspectorOverlayThreshold;

    private void ArrangeWorkspaceToolbar()
    {
        var chromeWidth = nativeWindowFrame ? 0 : systemCaptions ?
            systemCaptionSpace?.Width ?? DefaultSystemCaptionWidth : FallbackCaptionWidth * 3;
        var width = ActualWidth - chromeWidth;
        var tight = width is > 0 and < 282;
        var labels = width >= 505;
        CaptionForwardButton.Visibility = VisibleWhen(!tight);
        CaptionSearchButton.Visibility = VisibleWhen(RibbonHas("Search") && width >= 335);
        RibbonSearch.Visibility = FilesSearchButton.Visibility = VisibleWhen(RibbonHas("Search") && width < 335);
        QuickNoteLabel.Visibility = VisibleWhen(labels);
#if MERCURY_FULL
        AskMercuryLabel.Visibility = VisibleWhen(labels);
#endif
        ToggleInspectorButton.Visibility = VisibleWhen(Ui.Backlinks && width >= 405);
        DesktopMenu.Visibility = VisibleWhen(Ui.NativeMenu && width >= 760);
        WorkspaceLocationButton.MaxWidth = width >= 600 ? 205 : width >= 282 ? 132 : 50;
        WorkspaceLocationText.Visibility = VisibleWhen(!tight);
        CompactWorkspaceGlyph.Visibility = VisibleWhen(tight);
    }

    private void LayoutPanes()
    {
        if (!ready)
            return;
        var filesOverlay = FilesUseOverlay;
        var inspectorOverlay = InspectorUsesOverlay;
        if ((overlay == Overlay.Files && !filesOverlay) || (overlay == Overlay.Inspector && !inspectorOverlay))
        {
            if (overlay == Overlay.Files) filesVisible = true;
            else if (graphActive) graphInspector = true;
            else inspectorVisible = true;
            overlay = Overlay.None;
        }
        ArrangeWorkspaceToolbar();
        var files = filesOverlay ? overlay == Overlay.Files : filesVisible;
        var inspector = Ui.Backlinks && (inspectorOverlay ? overlay == Overlay.Inspector : graphActive ? graphInspector : inspectorVisible);
        var iconsOnly = !files && Ui.ShowRibbon;
        backlinksVisible = inspector;
        var revealFiles = files && ExpandedSidebar.Visibility != Visibility.Visible;
        var revealInspector = inspector && InspectPane.Visibility != Visibility.Visible;
        Grid.SetColumn(FilesPane, filesOverlay && files ? 1 : 0);
        Grid.SetColumn(InspectPane, inspectorOverlay ? 1 : 2);
        Panel.SetZIndex(FilesPane, filesOverlay && files ? 2 : 0);
        Panel.SetZIndex(InspectPane, inspectorOverlay ? 3 : 0);
        var available = Math.Max(0, WorkspaceWidth - 386);
        var rightWidth = Math.Clamp(inspectorWidth, 234, Math.Max(234, available - (files ? 164 : 0)));
        var leftWidth = Math.Clamp(filesWidth, 164, Math.Max(164, available - (inspector && !inspectorOverlay ? rightWidth : 0)));
        FilesColumn.Width = new GridLength(!filesOverlay && files ? leftWidth : iconsOnly ? 46 : 0);
        InspectColumn.Width = new GridLength(!inspectorOverlay && inspector ? rightWidth : 0);
        FilesPane.Visibility = VisibleWhen(files || iconsOnly);
        ExpandedSidebar.Visibility = VisibleWhen(files);
        CollapsedSidebar.Visibility = VisibleWhen(iconsOnly);
        InspectPane.Visibility = inspector ? Visibility.Visible : Visibility.Collapsed;
        FilesPane.HorizontalAlignment = filesOverlay && files ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        InspectPane.HorizontalAlignment = inspectorOverlay ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        var overlayWidth = Math.Max(120, WorkspaceWidth);
        FilesPane.Width = filesOverlay && files ? Math.Min(overlayWidth, 258) : double.NaN;
        InspectPane.Width = inspectorOverlay ? Math.Min(Math.Max(140, overlayWidth - (inspector && files && !filesOverlay ? leftWidth : 0)), 322) : double.NaN;
        FilesPane.CornerRadius = new CornerRadius(filesOverlay && files ? 8 : 0);
        FilesPane.Margin = new Thickness(filesOverlay && files ? 6 : 0);
        FilesPane.BorderThickness = filesOverlay && files ? new Thickness(1) : new Thickness(0, 0, 1, 0);
        InspectPane.CornerRadius = new CornerRadius(inspectorOverlay ? 8 : 0);
        InspectPane.Margin = new Thickness(inspectorOverlay ? 6 : 0);
        InspectPane.BorderThickness = inspectorOverlay ? new Thickness(1) : new Thickness(1, 0, 0, 0);
        OverlayShield.Visibility = VisibleWhen(overlay != Overlay.None);
        HideInspectorOverlayButton.Visibility = VisibleWhen(inspectorOverlay);
        FilesGrip.Visibility = VisibleWhen(!filesOverlay && files);
        InspectGrip.Visibility = VisibleWhen(!inspectorOverlay && inspector);
        MainPane.IsEnabled = overlay == Overlay.None;
        var sidebarLabel = files ? "Collapse sidebar" : "Expand sidebar";
        CaptionSidebarToggle.ToolTip = sidebarLabel;
        AutomationProperties.SetName(CaptionSidebarToggle, sidebarLabel);
        ToggleInspectorButton.ToolTip = inspector ? "Hide backlinks" : "Show backlinks";
        AutomationProperties.SetName(ToggleInspectorButton, (string)ToggleInspectorButton.ToolTip);
        Mark(CaptionSidebarToggle, files);
        Mark(ToggleInspectorButton, inspector);
        Mark(RibbonGraph, graphActive);
        GraphNav.Visibility = VisibleWhen(Ui.Graph);
        RibbonGraph.Visibility = VisibleWhen(Ui.Graph && !files && RibbonHas("Graph view"));
        var shortWindow = ActualHeight > 0 && ActualHeight / UiScale < 475;
        var contentWidth = WorkspaceWidth - FilesColumn.Width.Value - InspectColumn.Width.Value;
        var split = document is not null && !graphActive && contentWidth >= 742;
        var splitChanged = split != collectionBesideDocument;
        collectionBesideDocument = split;
        CollectionColumn.Width = new GridLength(split ? 258 : 0);
        CollectionDivider.Visibility = VisibleWhen(split);
        Grid.SetColumn(LibraryPane, split ? 0 : 1);
        LibraryPane.Visibility = VisibleWhen(!graphActive && (document is null || split));
        var inset = contentWidth < 550 ? 14 : 25;
        LibraryPane.Margin = split ? new Thickness(10, 10, 10, 6) : new Thickness(inset, shortWindow ? 7 : 16, inset, 11);
        EditorPane.Margin = new Thickness(inset, 9, inset, 9);
        TitleBox.FontSize = contentWidth < 550 ? 24 : 29;
        LibraryTitle.FontSize = split ? 15 : 23;
        LibraryDescription.Visibility = VisibleWhen(!split && !shortWindow && LibraryDescription.Text.Length > 0);
        LibraryToolbar.Margin = new Thickness(0, 5, 0, 5);
        LibraryToolbar.Padding = new Thickness(0, 1, 0, 4);
        var compactTools = split || WorkspaceWidth < 460;
        LibraryFiltersLabel.Visibility = VisibleWhen(!compactTools);
        CompactFilterIcon.Visibility = VisibleWhen(compactTools);
        FilterButton.Padding = compactTools ? new Thickness(8, 4, 8, 4) : new Thickness(12, 5, 12, 5);
        ViewButtons.Margin = new Thickness(0, 0, compactTools ? 3 : 7, 0);
        SearchRow.Margin = new Thickness(0, split || shortWindow ? 6 : 10, 0, 0);
        SearchBox.Height = 32;
        FilterRow.Margin = new Thickness(0, 0, 0, shortWindow ? 2 : 8);
        ResultSummary.Margin = new Thickness(0, 1, 0, shortWindow ? 3 : 8);
        RefreshRecordingActions();
        if (splitChanged) RefreshLibrary();
        if (revealFiles) Views.Motion.Reveal(FilesPane, offsetX: filesOverlay ? -7 : 0);
        if (revealInspector) Views.Motion.Reveal(InspectPane, offsetX: inspectorOverlay ? 7 : 0);
    }

    private void FilesGripDrag(object sender, DragDeltaEventArgs e)
    {
        filesWidth = Math.Clamp(FilesColumn.ActualWidth + e.HorizontalChange, 164, 390);
        LayoutPanes();
    }

    private void InspectGripDrag(object sender, DragDeltaEventArgs e)
    {
        inspectorWidth = Math.Clamp(InspectColumn.ActualWidth - e.HorizontalChange, 234, 430);
        LayoutPanes();
    }

    private void ToggleFilesClick(object sender, RoutedEventArgs e)
    {
        if (SettingsHost.IsVisible) return;
        if (FilesUseOverlay)
            overlay = overlay == Overlay.Files ? Overlay.None : Overlay.Files;
        else
        {
            overlay = Overlay.None;
            filesVisible = !filesVisible;
        }
        LayoutPanes();
        ShowInspectorPage();
    }

    private void ToggleInspectClick(object sender, RoutedEventArgs e)
    {
        if (!Ui.Backlinks) return;
        if (InspectorUsesOverlay)
            overlay = overlay == Overlay.Inspector ? Overlay.None : Overlay.Inspector;
        else if (graphActive)
            graphInspector = !graphInspector;
        else inspectorVisible = !inspectorVisible;
        LayoutPanes();
        ShowInspectorPage();
    }

    private void RevealInspector()
    {
        if (!Ui.Backlinks) return;
        if (InspectorUsesOverlay)
            overlay = Overlay.Inspector;
        else if (graphActive)
            graphInspector = true;
        else
            inspectorVisible = true;
        LayoutPanes();
        ShowInspectorPage();
    }

    private void ShowInspectorPage()
    {
        LinksPanel.Visibility = backlinksVisible ? Visibility.Visible : Visibility.Collapsed;
        if (backlinksVisible)
            RefreshNoteLinks();
    }

    private void CloseOverlay()
    {
        overlay = Overlay.None;
        LayoutPanes();
    }

    private void DismissPaneOverlay(object sender, MouseButtonEventArgs e) => CloseOverlay();

    private void OpenDocument(Document entry, bool focus = false)
    {
        if (entry == document && !focus)
            return;
        if (busy || !TrySaveNote(showDialog: true))
            return;
        var project = entry.Audio ? workspace.Recordings.GetValueOrDefault(entry.Id)?.ProjectId :
            workspace.Notes.GetValueOrDefault(entry.Id)?.Info.ProjectId;
        if (workspace.ProjectIsTrashed(project))
        {
            Status("Restore the project from Trash to open this item.");
            return;
        }
        var enteringPane = document?.Audio != entry.Audio;
#if MERCURY_FULL
        if (entry != document) CloseConceptReview();
#endif
        graphActive = false;
        ReleaseGraph();
        GraphPage.Visibility = Visibility.Collapsed;
        CloseOverlay();
        if (!tabs.Contains(entry)) tabs.Add(entry);
        document = entry;
        EditorPane.Visibility = entry.Audio ? Visibility.Collapsed : Visibility.Visible;
        RecordingPane.Visibility = entry.Audio ? Visibility.Visible : Visibility.Collapsed;
        if (entry.Audio)
        {
            LeaveSpatialNote();
            ShowRecording(entry.Id);
        }
        else
            ShowNote(entry.Id, focus);
        LayoutPanes();
        SelectCurrentEntry();
        RebuildTabs();
        UpdateSidebarSelection();
        if (enteringPane) Views.Motion.Reveal(entry.Audio ? RecordingPane : EditorPane);
        RefreshNoteLinks();
        RefreshNoteComposeTools();
        RememberLocation();
    }

    private bool ShowLibrary(bool refresh = true, bool rememberLocation = true)
    {
        if (busy || !TrySaveNote(showDialog: true))
            return false;
        var reveal = !LibraryPane.IsVisible;
#if MERCURY_FULL
        CloseConceptReview();
#endif
        LeaveSpatialNote();
        graphActive = false;
        ReleaseGraph();
        GraphPage.Visibility = Visibility.Collapsed;
        HideWikiSuggestions();
        CloseOverlay();
        document = null;
        editorNote = null;
        LibraryPane.Visibility = Visibility.Visible;
        EditorPane.Visibility = RecordingPane.Visibility = Visibility.Collapsed;
        LayoutPanes();
        RebuildTabs();
        UpdateSidebarSelection();
        if (reveal) Views.Motion.Reveal(LibraryPane);
        if (refresh) RefreshLibrary();
        RefreshNoteLinks();
        RefreshNoteComposeTools();
        if (rememberLocation) RememberLocation();
        return true;
    }

    private void CloseTab(Document entry)
    {
        if (busy || entry == document && !TrySaveNote(showDialog: true))
            return;
        var index = tabs.IndexOf(entry);
        if (index < 0) return;
        tabs.Remove(entry);
#if MERCURY_FULL
        ForgetConceptReview(entry.Id, entry.Audio);
#endif
        if (entry == document)
        {
            if (tabs.Count > 0) OpenDocument(tabs[Math.Clamp(index - 1, 0, tabs.Count - 1)]);
            else ShowLibrary();
        }
        else RebuildTabs();
    }

    private void TabsMenuClick(object sender, RoutedEventArgs e)
    {
        var choices = new List<(string, Action)>();
        foreach (var tab in tabs)
        {
            var title = tab.Audio ? workspace.Recordings.GetValueOrDefault(tab.Id)?.Title : workspace.Notes.GetValueOrDefault(tab.Id)?.Info.Title;
            if (title is not null)
                choices.Add((tab.Audio ? $"Recording · {title}" : title, () => OpenDocument(tab)));
        }
        HeaderMenu(TabsMenuButton, choices.ToArray());
    }

    private void WorkspaceMenuClick(object sender, RoutedEventArgs e)
    {
        var entries = new List<(string, Action)>();
        if (!CaptionSearchButton.IsVisible) entries.Add(("Search workspace", BeginSearch));
        if (!CaptionForwardButton.IsVisible && HistoryIndex(1) >= 0) entries.Add(("Go forward", () => NavigateHistory(1)));
        if (Ui.Backlinks && !ToggleInspectorButton.IsVisible)
            entries.Add((backlinksVisible ? "Hide backlinks" : "Show backlinks", () => ToggleInspectClick(sender, e)));
        if (Application.Current is App app)
            entries.Add(("Mercury Search", app.ShowSearch));
        entries.Add(("Settings", OpenSettings));
        entries.Add(("Open workspace folder", () => Run(() => ShellOpen(workspace.Root), "Open workspace folder")));
        HeaderMenu(WorkspaceMenuButton, entries.ToArray());
    }

    private void ResetWorkspaceUi()
    {
#if MERCURY_FULL
        CloseConceptReview();
#endif
#if MERCURY_FULL
        foreach (var tab in tabs)
            ForgetConceptReview(tab.Id, tab.Audio);
#endif
        tabs.Clear();
        graphActive = graphInspector = false;
        graphCenter = null;
        editorNote = null;
        dirty = false;
        selectedFolder = selectedProject = null;
        scope = Scope.All;
        navigationHistory.Clear();
        navigationIndex = -1;
        showingAudio = false;
        searchAcrossLibrary = true;
        SearchBox.Clear();
        FilterRow.Visibility = Visibility.Collapsed;
        TagFilter.ItemsSource = null;
        DateFilter.SelectedIndex = 0;
        WorkspaceNameText.Text = Path.GetFileName(workspace.Root);
        AutomationProperties.SetName(WorkspaceNameButton, "Open workspace folder");
        WorkspaceNameButton.ToolTip = workspace.Root;
        RebuildTree();
        ShowLibrary();
        ShowInspectorPage();
        if (workspace.RecoveryMessages.Count > 0)
        {
            Status(workspace.RecoveryMessages[0]);
            StatusMessage.ToolTip = string.Join("\n", workspace.RecoveryMessages);
        }
        else Status("Ready");
    }

    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (busy || !TrySaveNote(showDialog: true))
        {
            e.Cancel = true;
            return;
        }
        if (capture is { } session)
        {
            closeAfterRecording = true;
            e.Cancel = true;
            session.Stop();
            UpdateCaptureControls();
            return;
        }
#if MERCURY_FULL
        if (aiJobs.IsBusy)
        {
            closeAfterAi = true;
            e.Cancel = true;
            aiJobs.Cancel();
            return;
        }
#endif
    }

    private void Run(Action action, string name)
    {
        if (busy)
            return;
        try { action(); }
        catch (Exception ex) when (IsExpected(ex)) { ShowError(name, ex); }
    }

    private static bool IsExpected(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidDataException
        or ArgumentException or InvalidOperationException or COMException or Win32Exception or NotSupportedException;

    private void ShowError(string title, Exception ex)
    {
        App.WorkspaceLog("Workspace", $"{ex.GetType().Name} · 0x{ex.HResult:X8}");
        Status(ex.Message, error: true);
        Views.LocalDialog.Notice(this, title, ex.Message);
    }

    private void Status(string message, bool error = false)
    {
        StatusMessage.Text = message;
        StatusMessage.ToolTip = message;
        StatusMessage.SetResourceReference(TextBlock.ForegroundProperty, error ? "Danger" : "Muted");
    }

    private void Remember(Preferences value)
    {
        preferences = value;
        if (isolated)
            return;
        try { App.SavePreferences(value); }
        catch (Exception ex) when (IsExpected(ex)) { Status($"Could not save preferences. {ex.Message}", error: true); }
    }

    private static void Mark(Button button, bool selected)
    {
        var tag = selected ? "Selected" : null;
        if (!Equals(button.Tag, tag)) button.Tag = tag;
    }

    private static ContextMenu BuildMenu()
    {
        var popup = new ContextMenu();
        popup.SetResourceReference(StyleProperty, "MenuStyle");
        popup.Opened += (_, _) =>
        {
            if (popup.Template?.FindName("ContextMenuScrollViewer", popup) is ScrollViewer content)
                Views.Motion.Reveal(content, offsetY: -2);
        };
        return popup;
    }

    private static void FillMenu(ContextMenu popup, (string Label, Action Action)[] entries)
    {
        popup.Items.Clear();
        AddMenuItems(popup, entries);
    }

    private static void AddMenuItems(ContextMenu popup, (string Label, Action Action)[] entries)
    {
        foreach (var (label, action) in entries)
        {
            var item = new MenuItem { Header = label };
            var destructive = label.StartsWith("Delete", StringComparison.Ordinal) || label.StartsWith("Move to Trash", StringComparison.Ordinal);
            item.SetResourceReference(StyleProperty, destructive ? "DangerMenuItemStyle" : "MenuItemStyle");
            item.Click += (_, _) => action();
            popup.Items.Add(item);
        }
    }

    private static void AttachContextMenu(FrameworkElement anchor, Func<(string Label, Action Action)[]> entries)
    {
        var popup = BuildMenu();
        FillMenu(popup, entries());
        anchor.ContextMenu = popup;
        anchor.ContextMenuOpening += (_, _) => FillMenu(popup, entries());
    }

    private static void Menu(FrameworkElement anchor, params (string Label, Action Action)[] entries)
    {
        var popup = BuildMenu();
        popup.PlacementTarget = anchor;
        popup.Placement = PlacementMode.Bottom;
        popup.VerticalOffset = 4;
        FillMenu(popup, entries);
        popup.IsOpen = true;
    }

    private void HeaderMenu(FrameworkElement anchor, (string Label, Action Action)[] entries)
    {
        var popup = BuildMenu();
        PlaceMenuInWindow(popup, anchor, alignRight: true);
        FillMenu(popup, entries);
        popup.IsOpen = true;
    }

    private void PlaceMenuInWindow(ContextMenu popup, FrameworkElement anchor, bool alignRight, bool matchAnchorWidth = false,
        Point? atPointer = null)
    {
        var dpi = VisualTreeHelper.GetDpi(anchor);
        var gap = 4 * dpi.DpiScaleY;
        Rect ClientBounds() => new(WindowContent.PointToScreen(new Point()),
            WindowContent.PointToScreen(new Point(WindowContent.ActualWidth, WindowContent.ActualHeight)));
        var client = ClientBounds();
        var below = client.Bottom - (atPointer?.Y ?? anchor.PointToScreen(new Point(0, anchor.ActualHeight)).Y);
        var above = (atPointer?.Y ?? anchor.PointToScreen(new Point()).Y) - client.Top;
        var scale = Math.Max(1, UiScale);
        popup.MaxWidth = Math.Clamp((client.Width - 2 * gap) / (dpi.DpiScaleX * scale), 1, 360);
        popup.MinWidth = Math.Min(170, popup.MaxWidth);
        popup.MaxHeight = Math.Clamp((Math.Max(below, above) - 2 * gap) / (dpi.DpiScaleY * scale), 1, 420);
        if (matchAnchorWidth) popup.Width = Math.Min(anchor.ActualWidth, popup.MaxWidth);
        popup.PlacementTarget = anchor;
        popup.Placement = PlacementMode.Custom;
        popup.CustomPopupPlacementCallback = (menu, target, _) =>
        {
            // WPF supplies these sizes in screen pixels, including Windows display scaling.
            var origin = anchor.PointToScreen(new Point());
            var bounds = ClientBounds();
            var left = Math.Clamp(atPointer?.X ?? (alignRight ? origin.X + target.Width - menu.Width : origin.X), bounds.Left + gap,
                Math.Max(bounds.Left + gap, bounds.Right - gap - menu.Width));
            var belowAnchor = (atPointer?.Y ?? origin.Y + target.Height) + gap;
            var desiredTop = belowAnchor + menu.Height <= bounds.Bottom - gap ? belowAnchor : (atPointer?.Y ?? origin.Y) - gap - menu.Height;
            var top = Math.Clamp(desiredTop, bounds.Top + gap,
                Math.Max(bounds.Top + gap, bounds.Bottom - gap - menu.Height));
            return [new CustomPopupPlacement(new Point(left - origin.X, top - origin.Y), PopupPrimaryAxis.None)];
        };
    }

    private void WorkspaceFolderClick(object sender, RoutedEventArgs e) =>
        Run(() => ShellOpen(workspace.Root), "Open workspace folder");

    private static void ShellOpen(string location) =>
        Process.Start(new ProcessStartInfo(location) { UseShellExecute = true });

    private Brush ColorFor(Guid? project)
    {
        if (project is Guid id && workspace.Projects.TryGetValue(id, out var item))
        {
            var index = Array.FindIndex(ProjectColors, color => color.Key == item.Color);
            if (index >= 0)
                return new SolidColorBrush(isDark ? ProjectColors[index].Dark : ProjectColors[index].Light);
        }
        return (Brush)FindResource("Trace");
    }

}
