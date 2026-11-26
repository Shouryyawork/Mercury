using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Foldwell.Storage;
using Foldwell.Views;

namespace Foldwell;

public partial class MainWindow
{
    private const double PlanDefaultWidth = 960;
    private const double PlanDefaultHeight = 1060;
    private bool planDrawingTool;
    private bool openPlanWithPen;
    private InkTool planTool = InkTool.Pen;
    private InkColor planColor = InkColor.Ink;
    private float planWidth = 3;

    private void InitializePlanEditor()
    {
        spatialBoard.Drawing.HistoryChanged += UpdatePlanHistory;
        spatialBoard.Drawing.CapacityReached += () => Status("This plan has reached its drawing limit. Erase a stroke to make room.", error: true);
        RefreshPlanPen();
    }

    private void ArrangeNoteToolbar()
    {
        var compact = EditorPane.ActualWidth > 0 && EditorPane.ActualWidth < 468;
        var row = compact ? 1 : 0;
        Grid.SetRow(NoteComposeTools, row);
        Grid.SetRow(NoteToolbarRight, row);
        Grid.SetColumn(NoteComposeTools, compact ? 0 : 1);
        Grid.SetColumnSpan(NoteComposeTools, compact ? 2 : 1);
        NoteComposeTools.HorizontalAlignment = compact ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        Grid.SetColumnSpan(NoteToolbarLocation, compact ? 3 : 1);
        NoteToolbarLocation.MinHeight = compact ? 23 : 0;
        Grid.SetColumn(NoteToolbarRight, compact ? 1 : 2);
        Grid.SetColumnSpan(NoteToolbarRight, compact ? 2 : 1);
    }

    private void PlanModeClick(object sender, RoutedEventArgs e) => OpenPlanMode();

    private void OpenPlanMode() => Run(() =>
    {
        if (editorNote is not { } source || busy || source.Info.State == EntryState.Trash ||
            workspace.HasUnavailableCanvas(source.Info.Id) || !TrySaveNote(showDialog: true)) return;
        if (ShowingPlan)
        {
            if (ReadViewer.IsVisible) { ResumePlanDrawing(); return; }
            SetPlanDrawing(!planDrawingTool);
            return;
        }

        var content = spatialDraft?.Items.FirstOrDefault(item => item.Id == Guid.Empty)?.Bounds;
        var width = Math.Clamp(ShowingJournalObjects ? spatialBoard.CardBounds(Guid.Empty).Width : DocumentSurfaceHost.ActualWidth,
            480, PlanDefaultWidth);
        // Existing spatial notes already use their saved page coordinates.
        if (content is { } body) width = Math.Max(width, body.Width);
        var copy = workspace.CreatePlanCopy(source.Info.Id, width, PlanDefaultHeight);
        RebuildTree();
        openPlanWithPen = true;
        try { OpenDocument(new Document(copy.Info.Id, false)); }
        finally { openPlanWithPen = false; }
        if (editorNote?.Info.Id == copy.Info.Id)
        {
            FocusDrawing();
            Status("Plan copy saved.");
        }
    }, "Open Plan Mode");

    private void SetPlanDrawing(bool value)
    {
        spatialBoard.Drawing.Cancel();
        planDrawingTool = value && ShowingPlan && !ReadViewer.IsVisible;
        spatialBoard.UsePlanDrawing(planDrawingTool);
        JournalAddButton.Visibility = VisibleWhen(!planDrawingTool && CanEditSpatial);
        RefreshPlanToolbar();
        RefreshNoteComposeTools();
        if (!planDrawingTool && ShowingPlan && !ReadViewer.IsVisible) ActiveEditor.Focus();
    }

    private void RefreshPlanToolbar()
    {
        var plan = ShowingPlan;
        var reading = ReadViewer.Visibility == Visibility.Visible;
        PlanModeButton.Visibility = VisibleWhen(!reading && editorNote is { Info.State: not EntryState.Trash } note &&
            !workspace.HasUnavailableCanvas(note.Info.Id));
        PlanModeButton.ToolTip = plan
            ? planDrawingTool ? "Switch to editing the plan note" : "Draw on this plan"
            : "Plan Mode · Open a separate copy for drawing";
        PlanModeLabel.Visibility = VisibleWhen(!plan && EditorPane.ActualWidth >= 560);
        PlanModeButton.Width = PlanModeLabel.Visibility == Visibility.Visible ? 104 : 36;
        Mark(PlanModeButton, planDrawingTool && plan && !reading);
        PlanTools.Visibility = VisibleWhen(plan && !reading && planDrawingTool);
        PlanReturnButton.Visibility = VisibleWhen(plan && reading && SourcePlanNote() is not null);
        PlanDrawButton.Visibility = VisibleWhen(plan && reading && editorNote?.Info.State != EntryState.Trash);
        FormatButton.Visibility = VisibleWhen(!reading && !planDrawingTool);
        NoteStyleTools.Visibility = VisibleWhen(FormatButton.Visibility == Visibility.Visible || PlanModeButton.Visibility == Visibility.Visible);
        UpdatePlanHistory();
    }

    private NoteFile? SourcePlanNote() => editorNote?.Info.Plan is { } plan &&
        workspace.Notes.TryGetValue(plan.SourceNote, out var source) && source.Info.State != EntryState.Trash &&
        !workspace.ProjectIsTrashed(source.Info.ProjectId) ? source : null;

    private void PlanReturnClick(object sender, RoutedEventArgs e) => OpenOriginalNote();

    private void OpenOriginalNote()
    {
        if (SourcePlanNote() is { } source) OpenDocument(new Document(source.Info.Id, false));
    }

    private void PlanDrawClick(object sender, RoutedEventArgs e) => ResumePlanDrawing();

    private void ResumePlanDrawing()
    {
        if (!ShowingPlan || editorNote?.Info.State == EntryState.Trash) return;
        SetReadMode(false);
        SetPlanDrawing(true);
    }

    private void FocusDrawing() => Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
    {
        if (planDrawingTool && spatialBoard.Drawing.IsVisible)
        {
            spatialBoard.UsePlanDrawing(true);
            spatialBoard.Drawing.Focus();
        }
    }));

    private void UpdatePlanStrokes(InkStroke[] strokes)
    {
        if (editorNote?.Info.Plan is not { } drawing) return;
        var bounds = spatialBoard.PlanPageBounds;
        var updated = drawing with { Strokes = strokes, Width = bounds.Width, Height = bounds.Height, Left = bounds.Left, Top = bounds.Top };
        editorNote = editorNote with { Info = editorNote.Info with { Plan = updated } };
        spatialBoard.UpdatePlanDrawing(updated);
        MarkNoteDirty();
    }

    private void PlanToolClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { CommandParameter: string name } || !Enum.TryParse<InkTool>(name, out var tool)) return;
        spatialBoard.Drawing.Cancel();
        if (planTool != tool)
        {
            planTool = tool;
            planWidth = tool switch { InkTool.Pencil => 2, InkTool.Highlighter => 15, _ => 3 };
        }
        RefreshPlanPen();
        spatialBoard.Drawing.Focus();
    }

    private void PlanColorClick(object sender, RoutedEventArgs e)
    {
        NoteMenu(PlanColorButton, Enum.GetValues<InkColor>().Select(color => (color.ToString(), (Action)(() =>
        {
            planColor = color;
            RefreshPlanPen();
            spatialBoard.Drawing.Focus();
        }))).ToArray());
    }

    private void PlanWidthClick(object sender, RoutedEventArgs e)
    {
        var sizes = planTool == InkTool.Highlighter ? new float[] { 8, 15, 24 } : [1.5f, 3f, 6f, 10f];
        NoteMenu(PlanWidthButton, sizes.Select(size => ($"{size:g} px", (Action)(() =>
        {
            planWidth = size;
            RefreshPlanPen();
            spatialBoard.Drawing.Focus();
        }))).ToArray());
    }

    private void RefreshPlanPen()
    {
        spatialBoard.Drawing.Tool = planTool;
        spatialBoard.Drawing.Color = planColor;
        spatialBoard.Drawing.WidthOfTool = planWidth;
        spatialBoard.Drawing.SetDark(isDark);
        PlanSwatch.Fill = PlanInk.Brush(planColor, InkTool.Pen, isDark);
        PlanWidthButton.Content = $"{planWidth:g}";
        AutomationProperties.SetName(PlanWidthButton, $"Stroke width, {planWidth:g} pixels");
        AutomationProperties.SetName(PlanColorButton, $"Ink color, {planColor}");
        PlanWidthButton.IsEnabled = PlanColorButton.IsEnabled = planTool != InkTool.Eraser;
        Mark(PlanPenButton, planTool == InkTool.Pen);
        Mark(PlanPencilButton, planTool == InkTool.Pencil);
        Mark(PlanMarkerButton, planTool == InkTool.Highlighter);
        Mark(PlanEraserButton, planTool == InkTool.Eraser);
    }

    private void UpdatePlanHistory()
    {
        PlanUndoButton.IsEnabled = spatialBoard.Drawing.CanUndo;
        PlanRedoButton.IsEnabled = spatialBoard.Drawing.CanRedo;
    }

    private void PlanUndoClick(object sender, RoutedEventArgs e)
    {
        spatialBoard.Drawing.Undo();
        spatialBoard.Drawing.Focus();
    }

    private void PlanRedoClick(object sender, RoutedEventArgs e)
    {
        spatialBoard.Drawing.Redo();
        spatialBoard.Drawing.Focus();
    }

    private static DrawingBrush PlanPaper(Brush paper, Brush dot)
    {
        var tile = new DrawingGroup();
        using (var painter = tile.Open())
        {
            painter.DrawRectangle(paper, null, new Rect(0, 0, 20, 20));
            painter.DrawEllipse(dot, null, new Point(10, 10), .8, .8);
        }
        var brush = new DrawingBrush(tile)
        {
            TileMode = TileMode.Tile, ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(0, 0, 20, 20),
            ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, 20, 20)
        };
        brush.Freeze();
        return brush;
    }
}
