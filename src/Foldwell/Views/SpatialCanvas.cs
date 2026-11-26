using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Foldwell.Storage;

namespace Foldwell.Views;

public sealed partial class SpatialCanvas : Grid
{
    private const double MinimumZoom = .001;
    private const double ZoomStep = 1.16;

    private readonly Canvas surface = new();
    private readonly Canvas overlay = new() { IsHitTestVisible = false };
    private readonly Border planPage = new() { IsHitTestVisible = false, BorderThickness = new Thickness(1) };
    private readonly PlanInkLayer ink = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly Border marquee = new() { Visibility = Visibility.Collapsed, BorderThickness = new Thickness(1), Opacity = .52 };
    private readonly MatrixTransform camera = new();
    private readonly Dictionary<Guid, SpatialCard> cards = new();
    private readonly List<SpatialCard> ordered = new();
    private readonly HashSet<Guid> selected = new();
    private Func<SpatialItem, FrameworkElement>? createContent;
    private Func<SpatialItem, ContextMenu?>? buildMenu;
    private bool editable;
    private bool journal;
    private double journalWidth;
    private bool fitPending;
    private Vector pan;
    private Point? insertionPoint;
    private PlanDrawing? plan;
    private Rect planBounds = Rect.Empty;
    private bool fitPlanWidth;
    private double planFitTop;

    internal double Zoom { get; private set; } = 1;
    internal (double Zoom, Vector Offset) View => (camera.Matrix.M11, new Vector(camera.Matrix.OffsetX, camera.Matrix.OffsetY));
    internal bool IsEditingText => IsKeyboardFocusWithin && IsTextInput(Keyboard.FocusedElement as DependencyObject);
    internal IReadOnlyCollection<Guid> Selection => ordered.Where(IsSelected).Select(card => card.Item.Id).ToArray();
    internal Func<ContextMenu?>? BuildBackgroundMenu { get; set; }
    internal Point InsertionPoint
    {
        get
        {
            var viewport = new Rect(RenderSize);
            var point = insertionPoint is Point last && viewport.Contains(ToScreen(last))
                ? last : ToWorld(new Point(ActualWidth * .45, ActualHeight * .35));
            if (plan is not null)
                point = new Point(Math.Clamp(point.X, planBounds.Left + 12, planBounds.Right - 12),
                    Math.Clamp(point.Y, planBounds.Top + 12, planBounds.Bottom - 12));
            return new Point(ClampCoordinate(point.X), ClampCoordinate(point.Y));
        }
    }

    internal event Action<SpatialItem[]>? LayoutChanged;
    internal event Action? ZoomChanged;
    internal event Action? CopyRequested;
    internal event Action? PasteRequested;
    internal event Action? DuplicateRequested;
    internal event Action<InkStroke[]>? InkChanged
    {
        add => ink.Changed += value;
        remove => ink.Changed -= value;
    }
    internal PlanInkLayer Drawing => ink;
    internal Rect PlanPageBounds => planBounds;
    internal bool IsInsidePlan(Point point) => planBounds.Contains(point);

    public SpatialCanvas()
    {
        ClipToBounds = true;
        Focusable = true;
        SetResourceReference(BackgroundProperty, "Paper");
        SetResourceReference(FocusVisualStyleProperty, "KeyboardOutline");
        AutomationProperties.SetName(this, "Note canvas");
        surface.RenderTransform = camera;
        Children.Add(surface);
        marquee.SetResourceReference(Border.BackgroundProperty, "Selected");
        marquee.SetResourceReference(Border.BorderBrushProperty, "Accent");
        overlay.Children.Add(marquee);
        Children.Add(overlay);
        planPage.SetResourceReference(Border.BackgroundProperty, "PlanPageBrush");
        planPage.SetResourceReference(Border.BorderBrushProperty, "PlanPageBorder");
        planPage.SetValue(Panel.ZIndexProperty, -100);
        ink.SetValue(Panel.ZIndexProperty, 1000);
        SizeChanged += (_, _) =>
        {
            if (fitPending) Fit();
            else if (fitPlanWidth && plan is not null && !ink.IsDrawing) ShowPlanWidth();
        };
        IsVisibleChanged += (_, _) => { if (!IsVisible) EndGesture(commit: false); };
    }

    internal void Load(IEnumerable<SpatialItem> items, bool editable,
        Func<SpatialItem, FrameworkElement> createContent, Func<SpatialItem, ContextMenu?>? buildMenu = null, bool journal = false)
    {
        Clear();
        this.editable = editable;
        this.journal = journal;
        this.createContent = createContent;
        this.buildMenu = buildMenu;
        UpdateCanvasHelp();
        UpdateItems(items);
        InvalidateVisual();
    }

    private void UpdateCanvasHelp() =>
        AutomationProperties.SetHelpText(this, journal ? "Drag cards to move. Select a card to resize it."
            : "Scroll to pan. Control-scroll to zoom. Space-drag or middle-drag to pan.");

    internal void Clear()
    {
        EndGesture(commit: false);
        if (openMenu is { } menu) menu.IsOpen = false;
        foreach (var card in ordered) card.Content = null;
        surface.Children.Clear();
        ink.Load(null);
        plan = null;
        planBounds = Rect.Empty;
        fitPlanWidth = false;
        SetResourceReference(BackgroundProperty, "Paper");
        ordered.Clear();
        cards.Clear();
        createContent = null;
        buildMenu = null;
        editable = false;
        journal = false;
        MinWidth = MinHeight = 0;
        fitPending = false;
        SetSelection([]);
        InvalidateVisual();
    }

    internal void PresentPlan(PlanDrawing? value, bool canDraw, bool dark)
    {
        if (plan?.SourceNote != value?.SourceNote || !ReferenceEquals(plan?.Strokes, value?.Strokes))
            ink.Load(value);
        plan = value;
        ink.SetDark(dark);
        ink.Visibility = value is null ? Visibility.Collapsed : Visibility.Visible;
        ink.IsHitTestVisible = value is not null && canDraw;
        SetResourceReference(BackgroundProperty, value is null ? "Paper" : "PlanSurround");
        if (value is null) return;
        if (planPage.Parent is null) surface.Children.Add(planPage);
        if (ink.Parent is null) surface.Children.Add(ink);
        UpdatePlanBoundary();
    }

    internal void UpdatePlanDrawing(PlanDrawing drawing) => plan = drawing;

    internal void SetPlanWritingBounds(Rect bounds)
    {
        if (!cards.TryGetValue(Guid.Empty, out var writing) || writing.DisplayBounds == bounds) return;
        writing.Position(bounds);
        UpdatePlanBoundary();
    }

    internal void UsePlanDrawing(bool value)
    {
        ink.IsHitTestVisible = plan is not null && value;
        Cursor = ink.IsHitTestVisible ? Cursors.Cross : null;
        if (ink.IsHitTestVisible)
        {
            SetSelection([]);
            ink.Focus();
        }
    }

    private void UpdatePlanBoundary()
    {
        if (plan is not { } drawing || ordered.Count == 0) return;
        var boundary = new Rect(drawing.Left, drawing.Top, drawing.Width, drawing.Height);
        foreach (var card in ordered)
        {
            var bounds = card.VisualBounds;
            bounds.Inflate(24, 24);
            boundary.Union(bounds);
        }
        planBounds = boundary;
        Canvas.SetLeft(planPage, planBounds.Left);
        Canvas.SetTop(planPage, planBounds.Top);
        planPage.Width = planBounds.Width;
        planPage.Height = planBounds.Height;
        Canvas.SetLeft(ink, planBounds.Left);
        Canvas.SetTop(ink, planBounds.Top);
        ink.Width = planBounds.Width;
        ink.Height = planBounds.Height;
        ink.SetPage(planBounds, (Vector)planBounds.TopLeft);
        AutomationProperties.SetName(planPage, "Note page boundary");
    }

    internal void UpdateItems(IEnumerable<SpatialItem> items)
    {
        if (createContent is not { } factory) return;
        EndGesture(commit: false);
        var next = items.ToArray();
        var ids = next.Select(item => item.Id).ToHashSet();
        foreach (var id in cards.Keys.Where(id => !ids.Contains(id)).ToArray())
        {
            var card = cards[id];
            card.Content = null;
            surface.Children.Remove(card);
            cards.Remove(id);
        }
        ordered.Clear();
        foreach (var item in next)
        {
            if (cards.TryGetValue(item.Id, out var card) && card.Item.Kind != item.Kind)
            {
                card.Content = null;
                surface.Children.Remove(card);
                cards.Remove(item.Id);
                card = null;
            }
            if (card is null)
            {
                card = new SpatialCard(item, editable, buildMenu is null ? null : ShowCardActions, journal) { Content = factory(item) };
                cards.Add(item.Id, card);
                surface.Children.Add(card);
                card.ShowSelection(IsSelected(card), Zoom);
            }
            else card.UpdateItem(item);
            ordered.Add(card);
        }
        UpdateZOrder();
        SetSelection(selected);
        UpdateJournalExtent();
        UpdatePlanBoundary();
    }

    internal void ReplaceContent(Guid id)
    {
        if (createContent is not { } factory || !cards.TryGetValue(id, out var card)) return;
        card.Content = null;
        card.Content = factory(card.Item);
        UpdatePlanBoundary();
    }

    internal void Select(Guid id, bool additive = false) => SetSelection(additive ? selected.Append(id) : [id]);
    internal void Select(IEnumerable<Guid> ids) => SetSelection(ids);

    internal void FocusSelection()
    {
        if (ordered.LastOrDefault(IsSelected) is { } card)
        {
            Reveal(card.Item.Id);
            card.Focus();
        }
        else Focus();
    }

    private bool IsSelected(SpatialCard card) => selected.Contains(card.Item.Id);

    private void SetSelection(IEnumerable<Guid> ids)
    {
        HashSet<Guid> next = editable ? ids.Where(cards.ContainsKey).ToHashSet() : [];
        if (selected.SetEquals(next)) return;
        foreach (var card in ordered)
        {
            var isSelected = next.Contains(card.Item.Id);
            if (isSelected != IsSelected(card)) card.ShowSelection(isSelected, Zoom);
        }
        selected.Clear();
        selected.UnionWith(next);
    }

    internal void DeleteSelection()
    {
        if (!editable || !selected.Any(id => id != Guid.Empty)) return;
        UpdateItems(ordered.Where(card => card.Item.Id == Guid.Empty || !IsSelected(card)).Select(card => card.Item));
        FocusSelection();
        CommitLayout();
    }

    internal void BringToFront() => Arrange(front: true);
    internal void SendToBack() => Arrange(front: false);

    private void Arrange(bool front)
    {
        if (!editable || selected.Count == 0) return;
        EndGesture(commit: false);
        var next = ordered.OrderBy(card => IsSelected(card) == front).ToArray();
        if (ordered.SequenceEqual(next)) return;
        ordered.Clear();
        ordered.AddRange(next);
        UpdateZOrder();
        CommitLayout();
    }

    private void UpdateZOrder()
    {
        for (var index = 0; index < ordered.Count; index++)
            SetZIndex(ordered[index], journal && ordered[index].Item.Id == Guid.Empty ? -1 : index);
    }

    internal void AlignLeft() => Align(left: true);
    internal void AlignTop() => Align(left: false);

    private void Align(bool left)
    {
        if (!editable || selected.Count < 2) return;
        EndGesture(commit: false);
        var group = ordered.Where(IsSelected).ToArray();
        var edge = group.Min(card => left ? card.Item.Bounds.X : card.Item.Bounds.Y);
        foreach (var card in group)
        {
            var bounds = ToRect(card.Item.Bounds);
            if (left) bounds.X = edge;
            else bounds.Y = edge;
            card.Position(bounds);
        }
        CommitBounds(group);
    }

    private void CommitBounds(IEnumerable<SpatialCard> group)
    {
        var changed = false;
        foreach (var card in group)
        {
            var bounds = card.DisplayBounds;
            var exact = card.Item.ExactImageBounds || card.ResizingImage;
            if (bounds == ToRect(card.Item.Bounds) && exact == card.Item.ExactImageBounds) continue;
            card.UpdateItem(card.Item with
            {
                Bounds = new SpatialBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height),
                ExactImageBounds = exact
            });
            changed = true;
        }
        if (changed) CommitLayout();
    }

    private void CommitLayout()
    {
        UpdateJournalExtent();
        UpdatePlanBoundary();
        LayoutChanged?.Invoke(ordered.Select(card => card.Item).ToArray());
    }

    internal Rect CardBounds(Guid id) => cards.TryGetValue(id, out var card) ? card.DisplayBounds : Rect.Empty;
    internal Rect VisualCardBounds(Guid id) => cards.TryGetValue(id, out var card) ? card.VisualBounds : Rect.Empty;

    internal void SetJournalWidth(double width)
    {
        if (!journal || !double.IsFinite(width) || width < 1) return;
        journalWidth = width;
        UpdateJournalExtent();
    }

    private void UpdateJournalExtent(bool expandOnly = false)
    {
        if (!journal || !cards.TryGetValue(Guid.Empty, out var writing)) return;
        var bounds = writing.DisplayBounds;
        var right = Math.Max(journalWidth, ordered.Max(card => card.VisualBounds.Right) + 8);
        var bottom = ordered.Max(card => card.Item.Id == Guid.Empty
            ? bounds.Bottom : card.VisualBounds.Bottom + 14);
        MinWidth = Math.Max(expandOnly ? MinWidth : 0, right + pan.X);
        MinHeight = Math.Max(expandOnly ? MinHeight : 1, bottom + pan.Y);
    }

    internal void SetJournalWritingBounds(Rect bounds)
    {
        if (!journal || !cards.TryGetValue(Guid.Empty, out var writing)) return;
        writing.Position(bounds);
        UpdateJournalExtent();
    }

    internal void ExpandJournalDragExtent()
    {
        UpdateJournalExtent(expandOnly: true);
    }

    internal void EnsureJournalOrigin()
    {
        if (!journal || ordered.Count == 0) return;
        var x = Math.Max(0, -ordered.Min(card => card.VisualBounds.Left));
        var y = Math.Max(0, -ordered.Min(card => card.VisualBounds.Top));
        SetView(1, new Vector(x, y));
        UpdateJournalExtent();
    }

    internal void ResetView()
    {
        EndGesture(commit: false);
        fitPending = false;
        insertionPoint = null;
        SetView(1, default);
    }

    internal void Fit()
    {
        if (ActualWidth <= 1 || ActualHeight <= 1) { fitPending = true; return; }
        EndGesture(commit: false);
        fitPending = false;
        fitPlanWidth = false;
        if (ordered.Count == 0) { ResetView(); return; }
        var bounds = Rect.Empty;
        foreach (var card in ordered) bounds.Union(card.VisualBounds);
        if (plan is not null) bounds.Union(planBounds);
        var width = ActualWidth - Math.Min(48, ActualWidth / 3);
        var height = ActualHeight - Math.Min(48, ActualHeight / 3);
        var zoom = Math.Clamp(Math.Min(width / bounds.Width, height / bounds.Height), MinimumZoom, 1);
        AnimateView(zoom, new Vector((ActualWidth - bounds.Width * zoom) / 2 - bounds.X * zoom,
            (ActualHeight - bounds.Height * zoom) / 2 - bounds.Y * zoom));
    }

    internal void ZoomBy(double multiplier) => ZoomAt(new Point(ActualWidth / 2, ActualHeight / 2), multiplier, animate: true);

    internal void ResetPlanView()
    {
        EndGesture(commit: false);
        fitPlanWidth = true;
        planFitTop = planBounds.Top;
        ShowPlanWidth();
    }

    private void ShowPlanWidth()
    {
        if (planBounds.IsEmpty || ActualWidth <= 1 || ActualHeight <= 1) return;
        var zoom = Math.Clamp((ActualWidth - 40) / planBounds.Width, MinimumZoom, 1);
        SetView(zoom, new Vector((ActualWidth - planBounds.Width * zoom) / 2 - planBounds.X * zoom, 17 - planFitTop * zoom));
    }

    internal bool FitsPlanWidth => fitPlanWidth;

    internal void RestorePlanView(double zoom, Vector offset, bool fitsWidth)
    {
        fitPlanWidth = fitsWidth;
        SetView(zoom, offset);
        if (fitsWidth) ShowPlanWidth();
    }

    private void ZoomAt(Point anchor, double multiplier, bool animate = false)
    {
        if (gesture is not null || ink.IsDrawing || !double.IsFinite(multiplier) || multiplier <= 0) return;
        var world = ToWorld(anchor);
        var zoom = Math.Clamp(Zoom * multiplier, MinimumZoom, 4);
        if (zoom == Zoom) return;
        fitPlanWidth = false;
        var position = anchor - new Point(world.X * zoom, world.Y * zoom);
        if (animate) AnimateView(zoom, position);
        else SetView(zoom, position);
    }

    internal void Reveal(Guid id)
    {
        if (gesture is not null || !cards.TryGetValue(id, out var card) || ActualWidth <= 1 || ActualHeight <= 1) return;
        var bounds = card.VisualBounds;
        var start = ToScreen(bounds.TopLeft);
        SetView(Zoom, pan + new Vector(RevealOffset(start.X, bounds.Width * Zoom, ActualWidth),
            RevealOffset(start.Y, bounds.Height * Zoom, ActualHeight)));
    }

    private static double RevealOffset(double start, double length, double limit)
    {
        if (start >= 0 && start + length <= limit) return 0;
        var margin = Math.Min(16, limit / 8);
        if (length >= limit - margin * 2) return start >= limit || start + length <= 0 ? margin - start : 0;
        return start < 0 ? margin - start : limit - margin - start - length;
    }

    private void SetView(double zoom, Vector offset)
    {
        StopViewAnimation();
        if (!planBounds.IsEmpty && ActualWidth > 1 && ActualHeight > 1)
        {
            var horizontal = Math.Min(36, ActualWidth * 0.25);
            var vertical = Math.Min(36, ActualHeight * 0.25);
            offset.X = Math.Clamp(offset.X, horizontal - planBounds.Right * zoom, ActualWidth - horizontal - planBounds.Left * zoom);
            offset.Y = Math.Clamp(offset.Y, vertical - planBounds.Bottom * zoom, ActualHeight - vertical - planBounds.Top * zoom);
        }
        if (zoom == Zoom && offset == pan) return;
        var zoomChanged = zoom != Zoom;
        Zoom = zoom;
        pan = offset;
        if (fitPlanWidth) planFitTop = (17 - pan.Y) / zoom;
        camera.Matrix = new Matrix(zoom, 0, 0, zoom, pan.X, pan.Y);
        InvalidateVisual();
        if (!zoomChanged) return;
        foreach (var card in ordered.Where(IsSelected)) card.ShowSelection(true, zoom);
        ZoomChanged?.Invoke();
    }

    private void AnimateView(double zoom, Vector offset)
    {
        var from = camera.Matrix;
        SetView(zoom, offset);
        if (Motion.Enabled && IsVisible && from != camera.Matrix)
        {
            camera.BeginAnimation(MatrixTransform.MatrixProperty, new CameraAnimation
            {
                From = from, To = camera.Matrix, Duration = TimeSpan.FromMilliseconds(160),
                FillBehavior = FillBehavior.Stop, DecelerationRatio = .85
            });
        }
    }

    private void StopViewAnimation()
    {
        if (camera.HasAnimatedProperties)
            camera.BeginAnimation(MatrixTransform.MatrixProperty, null);
    }

    private sealed class CameraAnimation : MatrixAnimationBase
    {
        internal Matrix From { get; init; }
        internal Matrix To { get; init; }
        protected override Freezable CreateInstanceCore() => new CameraAnimation { From = From, To = To };
        protected override Matrix GetCurrentValueCore(Matrix defaultOriginValue, Matrix defaultDestinationValue, AnimationClock clock)
        {
            var progress = clock.CurrentProgress ?? 1;
            var zoom = Interpolate(From.M11, To.M11);
            return new Matrix(zoom, 0, 0, zoom, Interpolate(From.OffsetX, To.OffsetX), Interpolate(From.OffsetY, To.OffsetY));
            double Interpolate(double from, double to) => from + (to - from) * progress;
        }
    }

    internal Point ToWorld(Point point)
    {
        var transform = camera.Matrix;
        transform.Invert();
        return transform.Transform(point);
    }

    internal Point ToScreen(Point point) => camera.Matrix.Transform(point);
    private static Rect ToRect(SpatialBounds bounds) => new(bounds.X, bounds.Y, bounds.Width, bounds.Height);
    private static double ClampCoordinate(double coordinate) => Math.Clamp(coordinate, -SpatialLayout.MaxCoordinate, SpatialLayout.MaxCoordinate);

    protected override AutomationPeer OnCreateAutomationPeer() => new CanvasAutomationPeer(this);

    private sealed class CanvasAutomationPeer(FrameworkElement owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => Owner is SpatialCanvas
            ? AutomationControlType.Pane : AutomationControlType.Group;
        protected override string GetClassNameCore() => Owner.GetType().Name;
    }

}
