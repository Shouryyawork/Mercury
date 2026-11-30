using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using Foldwell.Storage;
using Foldwell.Views;

namespace Foldwell;

public partial class MainWindow
{
    private const string SpatialClipboardFormat = "Foldwell.SpatialObjects.v1";
    private sealed record SpatialClipboard(Guid Workspace, SpatialItem[] Items);
    private readonly SpatialCanvas spatialBoard = new();
    private SpatialLayout? spatialDraft;
    private Guid? mountedSpatialNote;
    private bool mountedSpatialEditable;
    private bool mountedPlan;
    private readonly DispatcherTimer journalLayoutTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(85) };
    private bool updatingJournalLayout;
    private DispatcherOperation? pendingNoteLayout;

    private bool ShowingPlan => editorNote?.Info.Plan is not null && spatialDraft is not null;
    private bool CanEditSpatial => CanEditMedia && !planDrawingTool && ReadViewer.Visibility != Visibility.Visible &&
                                   editorNote is { } note && !workspace.HasUnavailableCanvas(note.Info.Id);
    private bool ShowingJournalObjects => !ShowingPlan && spatialDraft is { Items.Length: > 1 };
    private int SpatialCapacity => SpatialLayout.MaxItems - (spatialDraft?.Items.Length ?? 1);

    private void InitializeSpatialEditor()
    {
        AutomationProperties.SetName(spatialBoard, "Note canvas");
        AutomationProperties.SetAutomationId(spatialBoard, "SpatialBoard");
        SpatialViewport.Child = spatialBoard;
        spatialBoard.LayoutChanged += SpatialBoardChanged;
        spatialBoard.ObjectGestureEnded += QueueCommittedNoteLayout;
        spatialBoard.ZoomChanged += () => UpdateNoteZoomLabel();
        spatialBoard.InkChanged += UpdatePlanStrokes;
        spatialBoard.CopyRequested += CopySpatialSelection;
        spatialBoard.PasteRequested += () => PasteSpatialClipboard();
        spatialBoard.DuplicateRequested += DuplicateSpatialSelection;
        spatialBoard.BuildBackgroundMenu = BuildSpatialBackgroundMenu;
        spatialBoard.PlaceMenu = (menu, anchor, pointer) => PlaceMenuInWindow(menu, anchor, alignRight: false, atPointer: pointer);
        spatialBoard.ScrollJournalAtEdge = ScrollJournalAtEdge;
        spatialBoard.AllowDrop = true;
        spatialBoard.PreviewDragOver += SpatialDragOver;
        spatialBoard.PreviewDrop += SpatialDrop;
        journalLayoutTimer.Tick += (_, _) =>
        {
            journalLayoutTimer.Stop();
            ApplyNoteLayout();
        };
        JournalScroll.ScrollChanged += (_, e) =>
        {
            if (e.ViewportWidthChange != 0) QueueJournalLayout();
        };
        VisualBody.AddHandler(RequestBringIntoViewEvent, new RequestBringIntoViewEventHandler(KeepJournalCaretVisible));
        BodyBox.AddHandler(RequestBringIntoViewEvent, new RequestBringIntoViewEventHandler(KeepJournalCaretVisible));
        Closed += (_, _) =>
        {
            journalLayoutTimer.Stop();
            pendingNoteLayout?.Abort();
        };
    }

    private void LoadSpatialDraft(Note note)
    {
        UnmountSpatialLayout();
        JournalScroll.ScrollToHome();
        spatialDraft = note.Spatial;
    }

    private void LeaveSpatialNote()
    {
        UnmountSpatialLayout();
        spatialDraft = null;
    }

    private void UnmountSpatialLayout()
    {
        if (mountedSpatialNote is not null)
        {
            SetJournalInnerScrolling(journal: false);
            WrapJournalEditor([]);
            SpatialTextFlow.Apply(ReadViewer, []);
        }
        if (mountedSpatialNote is not null)
        {
            spatialBoard.Clear();
            mountedSpatialNote = null;
        }
        journalLayoutTimer.Stop();
        pendingNoteLayout?.Abort();
        if (ReferenceEquals(JournalScroll.Content, spatialBoard)) JournalScroll.Content = null;
        if (SpatialViewport.Child is null) SpatialViewport.Child = spatialBoard;
        if (NoteWritingSurface.Parent is null)
            DocumentSurfaceHost.Child = NoteWritingSurface;
        JournalScroll.Visibility = Visibility.Collapsed;
        SpatialHost.Visibility = Visibility.Collapsed;
        DocumentSurfaceHost.Visibility = Visibility.Visible;
    }

    private void ShowSpatialPresentation(bool reading)
    {
        JournalAddButton.Visibility = VisibleWhen(!reading && !planDrawingTool && CanEditSpatial);
        NoteZoomButton.Visibility = VisibleWhen(ShowingPlan);
        if ((!ShowingPlan && !ShowingJournalObjects) || spatialDraft is null || editorNote is null)
        {
            UnmountSpatialLayout();
            return;
        }

        var id = editorNote.Info.Id;
        var editable = !reading && editorNote.Info.State != EntryState.Trash;
        var plan = ShowingPlan;
        var newCamera = mountedSpatialNote != id || mountedPlan != plan;
        var view = spatialBoard.View;
        var fitsWidth = spatialBoard.FitsPlanWidth;
        if (newCamera || mountedSpatialEditable != editable)
        {
            if (DocumentSurfaceHost.Child == NoteWritingSurface)
                DocumentSurfaceHost.Child = null;
            if (plan && ReferenceEquals(JournalScroll.Content, spatialBoard))
            {
                JournalScroll.Content = null;
                SpatialViewport.Child = spatialBoard;
            }
            else if (!plan && SpatialViewport.Child == spatialBoard)
            {
                SpatialViewport.Child = null;
                JournalScroll.Content = spatialBoard;
            }
            SetJournalInnerScrolling(journal: true);
            // Old expanded notes keep their metadata. The regular editor always
            // presents the body as a page, with the saved media still in place.
            spatialBoard.Load(spatialDraft.Items, editable,
                item => item.Kind == SpatialKind.Body ? NoteWritingSurface : CreateSpatialCard(item, editable),
                BuildSpatialItemMenu, journal: !plan);
            mountedSpatialNote = id;
            mountedSpatialEditable = editable;
            mountedPlan = plan;
        }
        DocumentSurfaceHost.Visibility = Visibility.Collapsed;
        SpatialHost.Visibility = VisibleWhen(plan);
        JournalScroll.Visibility = VisibleWhen(!plan);
        if (plan)
        {
            spatialBoard.PresentPlan(editorNote.Info.Plan, editable && planDrawingTool, isDark);
            if (newCamera)
            {
                spatialBoard.ResetPlanView();
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    if (mountedSpatialNote == id && mountedPlan && spatialBoard.FitsPlanWidth) spatialBoard.ResetPlanView();
                }));
            }
            else spatialBoard.RestorePlanView(view.Zoom, view.Offset, fitsWidth);
        }
        else spatialBoard.EnsureJournalOrigin();
        UpdateNoteZoomLabel();
        QueueCommittedNoteLayout();
    }

    private SpatialLayout CreateSpatialLayout(bool showCanvas)
    {
        var layout = SpatialLayout.Create(showCanvas);
        var width = Math.Clamp(EditorPane.ActualWidth - 24, 250, SpatialLayout.MaxItemSize);
        var availableHeight = JournalScroll.IsVisible ? JournalScroll.ViewportHeight : DocumentSurfaceHost.ActualHeight;
        var height = Math.Clamp(availableHeight, 260, SpatialLayout.MaxItemSize);
        var body = layout.Items[0];
        return layout with { Items = [body with { Bounds = new SpatialBounds(0, 0, width, height) }] };
    }

    private SpatialItem? FindSpatialItem(Guid id) => spatialDraft?.Items.FirstOrDefault(item => item.Id == id);

    private void SetSpatialItems(SpatialItem[] items, bool synchronize = true, bool contentChanged = false)
    {
        if (!CanEditSpatial || spatialDraft is null || spatialDraft.Items.SequenceEqual(items)) return;
        var updated = spatialDraft with { Items = items };
        updated.Validate();
        spatialDraft = updated;
        if (mountedSpatialNote is null || !ShowingPlan && !ShowingJournalObjects)
        {
            ShowSpatialPresentation(reading: false);
            if (!ShowingJournalObjects && !ShowingPlan)
            {
                SetJournalInnerScrolling(journal: false);
                WrapJournalEditor([]);
            }
        }
        else if (synchronize) spatialBoard.UpdateItems(items);
        QueueCommittedNoteLayout();
        MarkNoteDirty();
#if MERCURY_FULL
        if (contentChanged) QueueConceptHighlights();
#endif
    }

    private SpatialItem? InsertSpatialItem(SpatialKind kind, string markdown, double width, double height, Point? location = null)
    {
        if (!CanEditSpatial || kind == SpatialKind.Body) return null;
        spatialDraft ??= CreateSpatialLayout(showCanvas: false);
        if (SpatialCapacity <= 0)
        {
            Status($"This canvas has {SpatialLayout.MaxItems} objects.", error: true);
            return null;
        }
        if (!ShowingPlan && location is null)
            width = Math.Min(width, Math.Max(62, JournalPlacementWidth - 34));
        var point = location ?? OpenSpatialPosition(width, height);
        var item = new SpatialItem(Guid.NewGuid(), kind, SpatialGeometry(point.X, point.Y, width, height), markdown);
        SetSpatialItems([.. spatialDraft.Items, item], contentChanged: true);
        spatialBoard.Select(item.Id);
        RevealSpatialItem(item.Id);
        return item;
    }

    private void UpdateSpatialItem(Guid id, string markdown, bool rebuildContent = true)
    {
        if (!CanEditSpatial || spatialDraft is null || FindSpatialItem(id) is not { } item ||
            item.Kind == SpatialKind.Body || item.Markdown == markdown) return;
        SetSpatialItems(spatialDraft.Items.Select(candidate => candidate.Id == id ? item with { Markdown = markdown } : candidate).ToArray(),
            contentChanged: true);
        if (rebuildContent) spatialBoard.ReplaceContent(id);
    }

    private static SpatialBounds SpatialGeometry(double x, double y, double width, double height) => new(
        Math.Clamp(x, -SpatialLayout.MaxCoordinate, SpatialLayout.MaxCoordinate),
        Math.Clamp(y, -SpatialLayout.MaxCoordinate, SpatialLayout.MaxCoordinate),
        Math.Clamp(width, SpatialLayout.MinItemSize, SpatialLayout.MaxItemSize),
        Math.Clamp(height, SpatialLayout.MinItemSize, SpatialLayout.MaxItemSize));

    private double JournalPlacementWidth =>
        JournalScroll.IsVisible && double.IsFinite(JournalScroll.ViewportWidth) && JournalScroll.ViewportWidth > 0
            ? Math.Min(EditorPane.ActualWidth, JournalScroll.ViewportWidth) : EditorPane.ActualWidth;

    private Point OpenSpatialPosition(double width, double height)
    {
        if (!ShowingPlan)
        {
            var visibleWidth = JournalPlacementWidth;
            var left = JournalScroll.IsVisible ? JournalScroll.HorizontalOffset - spatialBoard.ToScreen(new Point()).X : 0;
            var right = left + Math.Max(12, visibleWidth - width - 22);
            var y = 48d;
            if (VisualBody.IsVisible && VisualBody.CaretPosition.GetCharacterRect(LogicalDirection.Forward) is { IsEmpty: false } line)
                y = Math.Max(16, line.Bottom + VisualBody.VerticalOffset + 12);
            else if (ReadViewer.IsVisible)
                y = JournalScroll.VerticalOffset + 34;
            if (spatialDraft is { } journal)
            {
                foreach (var other in journal.Items.Where(item => item.Kind != SpatialKind.Body).OrderBy(item => item.Bounds.Y))
                    if (new Rect(right, y, width, height).IntersectsWith(new Rect(other.Bounds.X, other.Bounds.Y, other.Bounds.Width, other.Bounds.Height)))
                        y = other.Bounds.Y + other.Bounds.Height + 18;
            }
            return new Point(right, y);
        }
        var point = spatialBoard.InsertionPoint;
        if (spatialDraft is null) return point;
        var occupied = spatialDraft.Items.Select(item =>
            new Rect(item.Bounds.X - 16, item.Bounds.Y - 16, item.Bounds.Width + 32, item.Bounds.Height + 32)).ToArray();
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var candidate = new Rect(point, new Size(width, height));
            var right = occupied.Where(candidate.IntersectsWith).Select(rect => rect.Right).DefaultIfEmpty(point.X).Max();
            if (right <= point.X) break;
            point.X = right + 8;
        }
        return point;
    }

    private void JournalAddClick(object sender, RoutedEventArgs e) =>
        NoteMenu(JournalAddButton, SpatialAddCommands());

    private (string, Action)[] SpatialArrangeCommands()
    {
        var commands = new List<(string, Action)>();
        if (spatialBoard.Selection.Count > 0)
        {
            commands.Add(("Bring to front", spatialBoard.BringToFront));
            commands.Add(("Send to back", spatialBoard.SendToBack));
        }
        if (spatialBoard.Selection.Count > 1)
        {
            commands.Add(("Align left edges", spatialBoard.AlignLeft));
            commands.Add(("Align top edges", spatialBoard.AlignTop));
        }
        return [.. commands];
    }

    private ContextMenu? BuildSpatialItemMenu(SpatialItem item)
    {
        if (!CanEditSpatial) return null;
        var entries = new List<(string, Action)>();
        if (spatialBoard.Selection.Count <= 1 && FindSpatialItem(item.Id) is { Kind: not SpatialKind.Body } current)
            entries.AddRange(SpatialCardCommands(current));
        entries.Add(("Copy", CopySpatialSelection));
        entries.Add(("Duplicate", DuplicateSpatialSelection));
        entries.AddRange(SpatialArrangeCommands());
        if (spatialBoard.Selection.Any(id => id != Guid.Empty))
            entries.Add(("Delete from canvas", spatialBoard.DeleteSelection));
        var menu = BuildMenu();
        FillMenu(menu, [.. entries]);
        return menu;
    }

    private ContextMenu? BuildSpatialBackgroundMenu()
    {
        if (!CanEditSpatial) return null;
        var point = spatialBoard.InsertionPoint;
        var menu = BuildMenu();
        FillMenu(menu, [.. SpatialAddCommands(point), ("Paste", () => PasteSpatialClipboard(point))]);
        return menu;
    }

    private void UpdateNoteZoomLabel()
    {
        NoteZoomButton.Content = $"{spatialBoard.Zoom:P0}";
        AutomationProperties.SetName(NoteZoomButton, $"Canvas zoom, {spatialBoard.Zoom:P0}");
    }

    private void NoteZoomClick(object sender, RoutedEventArgs e) => NoteMenu(NoteZoomButton,
        [("Zoom in", () => spatialBoard.ZoomBy(1.2)), ("Zoom out", () => spatialBoard.ZoomBy(1 / 1.2)),
         ("Actual size", () => spatialBoard.ZoomBy(1 / spatialBoard.Zoom)), ("Fit width", spatialBoard.ResetPlanView),
         ("Fit whole page", spatialBoard.Fit)]);

    private void SpatialBoardChanged(SpatialItem[] items)
    {
        if (spatialDraft is not { } draft) return;
        if (!ShowingPlan)
            items = items.Select(item => item.Id == Guid.Empty
                ? draft.Items.First(candidate => candidate.Id == Guid.Empty) : item).ToArray();
        var contentChanged = !draft.Items.Where(item => item.Id != Guid.Empty).Select(item => (item.Id, item.Markdown))
            .SequenceEqual(items.Where(item => item.Id != Guid.Empty).Select(item => (item.Id, item.Markdown)));
        SetSpatialItems(items, synchronize: false, contentChanged: contentChanged);
    }

    private void SetJournalInnerScrolling(bool journal)
    {
        var scrollbar = journal ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        foreach (var editor in new Control[] { VisualBody, ReadViewer, BodyBox })
            ScrollViewer.SetVerticalScrollBarVisibility(editor, scrollbar);
    }

    private void JournalViewportChanged(object sender, SizeChangedEventArgs e) => QueueJournalLayout();

    private void JournalMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || Keyboard.Modifiers == ModifierKeys.Control && Ui.QuickFontAdjustment) return;
        if (VisualBody.IsMouseOver || ReadViewer.IsMouseOver || BodyBox.IsMouseOver)
        {
            JournalScroll.ScrollToVerticalOffset(JournalScroll.VerticalOffset - e.Delta / 2d);
            e.Handled = true;
        }
    }

    private bool ScrollJournalAtEdge(Point point)
    {
        var viewport = new Size(JournalScroll.ViewportWidth, JournalScroll.ViewportHeight);
        var offset = SpatialCanvas.EdgeScroll(new Point(point.X - JournalScroll.HorizontalOffset, point.Y - JournalScroll.VerticalOffset), viewport);
        if (offset.LengthSquared == 0) return false;
        spatialBoard.ExpandJournalDragExtent();
        var x = Math.Max(0, JournalScroll.HorizontalOffset + offset.X);
        var y = Math.Max(0, JournalScroll.VerticalOffset + offset.Y);
        JournalScroll.ScrollToHorizontalOffset(x);
        JournalScroll.ScrollToVerticalOffset(y);
        JournalScroll.UpdateLayout();
        return true;
    }

    private void KeepJournalCaretVisible(object sender, RequestBringIntoViewEventArgs e)
    {
        if (!JournalScroll.IsVisible || sender is not Control { IsKeyboardFocusWithin: true } editor ||
            !ReferenceEquals(e.TargetObject, editor)) return;
        var caret = editor == VisualBody
            ? VisualBody.CaretPosition.GetCharacterRect(LogicalDirection.Forward)
            : BodyBox.GetRectFromCharacterIndex(BodyBox.CaretIndex);
        if (caret.IsEmpty) return;
        var location = editor.TranslatePoint(caret.TopLeft, spatialBoard);
        if (location.Y < JournalScroll.VerticalOffset + 8)
            JournalScroll.ScrollToVerticalOffset(Math.Max(0, location.Y - 12));
        else if (location.Y + caret.Height > JournalScroll.VerticalOffset + JournalScroll.ViewportHeight - 10)
            JournalScroll.ScrollToVerticalOffset(location.Y + caret.Height + 24 - JournalScroll.ViewportHeight);
        e.Handled = true;
    }

    private void QueueJournalLayout()
    {
        if (mountedSpatialNote is null || updatingJournalLayout || spatialBoard.IsManipulatingObjects) return;
        journalLayoutTimer.Stop();
        journalLayoutTimer.Start();
    }

    private void QueueCommittedNoteLayout()
    {
        if (mountedSpatialNote is null || updatingJournalLayout || pendingNoteLayout?.Status == DispatcherOperationStatus.Pending) return;
        journalLayoutTimer.Stop();
        pendingNoteLayout = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(ApplyNoteLayout));
    }

    private void ApplyNoteLayout()
    {
        if (mountedSpatialNote is null || !EditorPane.IsVisible || spatialBoard.IsManipulatingObjects) return;
        if (!mountedPlan)
        {
            UpdateJournalLayout();
            return;
        }
        if (!SpatialHost.IsVisible || editorNote?.Info.Plan is null) return;
        var editor = ReadViewer.IsVisible ? ReadViewer : VisualBody;
        var writing = showMarkdown && ReadViewer.Visibility != Visibility.Visible ? (FrameworkElement)BodyBox : editor;
        var area = spatialBoard.CardBounds(Guid.Empty);
        if (area.IsEmpty) return;
        var available = new Size(area.Width, double.PositiveInfinity);
        writing.Measure(available);
        var savedHeight = spatialDraft!.Items.First(item => item.Id == Guid.Empty).Bounds.Height;
        var height = Math.Clamp(Math.Max(savedHeight, writing.DesiredSize.Height + 24), 1, SpatialLayout.MaxCoordinate);
        spatialBoard.SetPlanWritingBounds(new Rect(area.TopLeft, new Size(area.Width, height)));
        writing.UpdateLayout();
        if (!showMarkdown || editor == ReadViewer)
        {
            var exclusions = WritingExclusions(plan: true);
            if (editor == VisualBody) WrapJournalEditor(exclusions);
            else SpatialTextFlow.Apply(ReadViewer, exclusions, page: true);
        }
        writing.InvalidateMeasure();
        writing.Measure(available);
        height = Math.Clamp(Math.Max(height, writing.DesiredSize.Height + 24), 1, SpatialLayout.MaxCoordinate);
        spatialBoard.SetPlanWritingBounds(new Rect(area.TopLeft, new Size(area.Width, height)));
    }

    private Rect[] WritingExclusions(bool plan)
    {
        if (spatialDraft is not { } layout) return [];
        var area = spatialBoard.CardBounds(Guid.Empty);
        if (area.IsEmpty) return [];
        var items = plan ? layout.Items.Skip(Array.FindIndex(layout.Items, item => item.Id == Guid.Empty) + 1) : layout.Items.AsEnumerable();
        return items.Where(item => item.Id != Guid.Empty)
            .Select(item => spatialBoard.VisualCardBounds(item.Id))
            .Where(rect => !rect.IsEmpty && rect.Right > area.Left && rect.Left < area.Right && (!plan || rect.IntersectsWith(area)))
            .Select(rect => new Rect(rect.TopLeft - (Vector)area.TopLeft, rect.Size)).ToArray();
    }

    private void UpdateJournalLayout()
    {
        if (!ShowingJournalObjects || spatialDraft is null || !JournalScroll.IsVisible || mountedPlan ||
            updatingJournalLayout || spatialBoard.IsManipulatingObjects)
            return;
        updatingJournalLayout = true;
        try
        {
            var width = Math.Max(150, JournalPlacementWidth - 12);
            var height = Math.Max(240, JournalScroll.ViewportHeight);
            var editor = ReadViewer.Visibility == Visibility.Visible ? ReadViewer : VisualBody;
            var writing = showMarkdown && ReadViewer.Visibility != Visibility.Visible ? (FrameworkElement)BodyBox : editor;
            var measureWidth = Math.Max(width - 12, 1);
            var measure = new Size(measureWidth, double.PositiveInfinity);
            writing.Measure(measure);
            height = Math.Max(height, writing.DesiredSize.Height + 30);
            spatialBoard.SetJournalWidth(width);
            var bodyBounds = new Rect(0, 0, measureWidth, height);
            spatialBoard.SetJournalWritingBounds(bodyBounds);
            var horizontalOffset = JournalScroll.HorizontalOffset;
            var verticalOffset = JournalScroll.VerticalOffset;
            var origin = spatialBoard.ToScreen(new Point());
            spatialBoard.EnsureJournalOrigin();
            var originChange = spatialBoard.ToScreen(new Point()) - origin;
            if (originChange.X != 0) JournalScroll.ScrollToHorizontalOffset(horizontalOffset + originChange.X);
            if (originChange.Y != 0) JournalScroll.ScrollToVerticalOffset(verticalOffset + originChange.Y);
            spatialBoard.UpdateLayout();
            if (!showMarkdown || ReadViewer.Visibility == Visibility.Visible)
            {
                editor.UpdateLayout();
                var occupied = WritingExclusions(plan: false);
                if (editor == VisualBody) WrapJournalEditor(occupied);
                else SpatialTextFlow.Apply(ReadViewer, occupied, page: true);
            }
            writing.InvalidateMeasure();
            writing.Measure(measure);
            var finalHeight = Math.Max(height, writing.DesiredSize.Height + 30);
            if (finalHeight != bodyBounds.Height)
                spatialBoard.SetJournalWritingBounds(new Rect(bodyBounds.Location, new Size(bodyBounds.Width, finalHeight)));
        }
        finally { updatingJournalLayout = false; }
    }

    private void WrapJournalEditor(IReadOnlyList<Rect> occupied)
    {
        try { VisualBody.WrapAround(occupied, page: true); }
        catch (InvalidOperationException)
        {
            // Markdown remains canonical if a WPF formatting span cannot host an exclusion.
            var caret = lastEditSelection;
            RefreshNoteProjection();
            SelectNoteSource(caret.Start, caret.Length, focus: false);
        }
    }

    private void RevealSpatialItem(Guid id)
    {
        if (ShowingPlan)
        {
            spatialBoard.Reveal(id);
            return;
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!ShowingJournalObjects || spatialBoard.VisualCardBounds(id) is not { IsEmpty: false } bounds) return;
            UpdateJournalLayout();
            var p = spatialBoard.ToScreen(bounds.TopLeft);
            if (p.X < JournalScroll.HorizontalOffset || p.X + bounds.Width > JournalScroll.HorizontalOffset + JournalScroll.ViewportWidth)
                JournalScroll.ScrollToHorizontalOffset(Math.Max(0, p.X < JournalScroll.HorizontalOffset
                    ? p.X - 12 : p.X + bounds.Width - JournalScroll.ViewportWidth + 9));
            if (p.Y < JournalScroll.VerticalOffset || p.Y + bounds.Height > JournalScroll.VerticalOffset + JournalScroll.ViewportHeight)
                JournalScroll.ScrollToVerticalOffset(Math.Max(0, p.Y - 18));
        }));
    }

    private SpatialItem[] SelectedSpatialItems()
    {
        if (spatialDraft is null) return [];
        return spatialDraft.Items.Where(item => spatialBoard.Selection.Contains(item.Id))
            .Select(item => item.Kind == SpatialKind.Body ? item with { Kind = SpatialKind.Text, Id = Guid.NewGuid(), Markdown = BodyBox.Text } : item)
            .ToArray();
    }

    private void CopySpatialSelection() => Run(() =>
    {
        var items = SelectedSpatialItems();
        if (items.Length == 0) return;
        var data = new DataObject();
        data.SetText(string.Join("\n\n", items.Select(item => item.Markdown)));
        if (items.All(item => item.Markdown.Length <= SpatialLayout.MaxItemMarkdownLength))
            data.SetData(SpatialClipboardFormat, JsonSerializer.Serialize(new SpatialClipboard(workspace.Info.Id, items), LocalFiles.CompactJson), autoConvert: false);
        Clipboard.SetDataObject(data, copy: true);
        Status(items.Length == 1 ? "Copied canvas object." : $"Copied {items.Length} canvas objects.");
    }, "Copy canvas objects");

    private void DuplicateSpatialSelection() => Run(() =>
    {
        var items = SelectedSpatialItems();
        if (items.Length == 0) return;
        AddSpatialCopies(items, new Point(items.Min(item => item.Bounds.X) + 24, items.Min(item => item.Bounds.Y) + 24));
    }, "Duplicate canvas objects");

    private void AddSpatialCopies(SpatialItem[] items, Point destination)
    {
        if (!CanEditSpatial || items.Length == 0) return;
        spatialDraft ??= CreateSpatialLayout(showCanvas: false);
        if (items.Length > SpatialCapacity)
        {
            Status($"There is room for {SpatialCapacity} more canvas objects.", error: true);
            return;
        }
        var left = items.Min(item => item.Bounds.X);
        var top = items.Min(item => item.Bounds.Y);
        var copies = items.Select(item => item with
        {
            Id = Guid.NewGuid(),
            Bounds = SpatialGeometry(destination.X + item.Bounds.X - left, destination.Y + item.Bounds.Y - top,
                item.Bounds.Width, item.Bounds.Height)
        }).ToArray();
        SetSpatialItems([.. spatialDraft.Items, .. copies], contentChanged: true);
        spatialBoard.Select(copies.Select(item => item.Id));
        RevealSpatialItem(copies[0].Id);
    }

    private void PasteSpatialClipboard(Point? point = null) => Run(() =>
    {
        if (CanEditSpatial && Clipboard.GetDataObject() is { } data && !PasteSpatialObjects(data, point))
            Status("The clipboard has no canvas objects, images, files, links, or text.");
    }, "Paste onto canvas");

    private bool PasteSpatialObjects(IDataObject data, Point? point)
    {
        if (data.GetData(SpatialClipboardFormat, autoConvert: false) is not string json)
            return TryPasteSpatialData(data, point);
        if (json.Length > SpatialLayout.MaxItems * (SpatialLayout.MaxItemMarkdownLength + 256))
            throw new InvalidDataException("The copied canvas objects are too large.");
        SpatialClipboard? payload;
        try { payload = JsonSerializer.Deserialize<SpatialClipboard>(json, LocalFiles.CompactJson); }
        catch (JsonException ex) { throw new InvalidDataException("The clipboard has an invalid Mercury canvas object.", ex); }
        if (payload?.Items is not { Length: > 0 } items)
            throw new InvalidDataException("The clipboard has no Mercury canvas objects.");
        new SpatialLayout(true, [SpatialLayout.Create().Items[0], .. items]).Validate();
        if (payload.Workspace != workspace.Info.Id && items.Any(item => item.Kind is not (SpatialKind.Text or SpatialKind.Web) ||
            Knowledge.Links(item.Markdown).Any(link => Knowledge.LinkId(link.Url, "asset") is not null ||
                Knowledge.LinkId(link.Url, "audio") is not null || Knowledge.LinkId(link.Url, "note") is not null)))
        {
            Status("Copy objects with local attachments or references within their original workspace.", error: true);
            return true;
        }
        AddSpatialCopies(items, point ?? OpenSpatialPosition(items.Max(item => item.Bounds.Width), items.Max(item => item.Bounds.Height)));
        return true;
    }

    private static bool HasSpatialDropData(IDataObject data) =>
        data.GetDataPresent(DataFormats.FileDrop, false) || data.GetDataPresent(DataFormats.Bitmap, false) ||
        data.GetDataPresent("UniformResourceLocatorW", false) || data.GetDataPresent("UniformResourceLocator", false);

    private void SpatialDragOver(object sender, DragEventArgs e)
    {
        if (!CanEditSpatial || !HasSpatialDropData(e.Data)) return;
        e.Effects = SpatialCapacity > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void SpatialDrop(object sender, DragEventArgs e)
    {
        if (!CanEditSpatial || !HasSpatialDropData(e.Data)) return;
        e.Handled = true;
        var point = SpatialDropPosition(e);
        if (ShowingPlan && !spatialBoard.IsInsidePlan(point)) return;
        Run(() => PasteSpatialObjects(e.Data, point), "Add files to canvas");
    }

    private Point SpatialDropPosition(DragEventArgs e)
    {
        if (mountedSpatialNote is not null) return spatialBoard.ToWorld(e.GetPosition(spatialBoard));
        var point = e.GetPosition(VisualBody);
        return new Point(point.X, point.Y + VisualBody.VerticalOffset);
    }
}
