using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Foldwell.Storage;

namespace Foldwell.Views;

public sealed partial class SpatialCanvas
{
    private enum GestureKind { Move, Resize, Pan, Marquee }
    private sealed record Gesture(GestureKind Kind, MouseButton Button, Point Start, Vector Pan, ResizeEdges Edges,
        (SpatialCard Card, Rect Bounds, Rect VisualBounds)[] Frames, Guid[] Selection);

    private Gesture? gesture;
    private ContextMenu? openMenu;
    private Point lastPointer;
    private bool dragging;
    private System.Windows.Threading.DispatcherTimer? edgeScrollTimer;
    internal Func<Point, bool>? ScrollJournalAtEdge { get; set; }
    internal bool IsManipulatingObjects => gesture?.Kind is GestureKind.Move or GestureKind.Resize;
    internal event Action? ObjectGestureEnded;

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseDown(e);
        var point = e.GetPosition(this);
        var source = e.OriginalSource as DependencyObject;
        var card = FindAncestor<SpatialCard>(source);
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (!journal && !ink.IsDrawing && (e.ChangedButton == MouseButton.Middle ||
            e.ChangedButton == MouseButton.Left && Keyboard.IsKeyDown(Key.Space) && !IsEditingText))
        {
            Focus();
            e.Handled = Begin(GestureKind.Pan, e.ChangedButton, point);
            return;
        }
        if (ink.IsHitTestVisible) return;
        if (!editable || e.ChangedButton != MouseButton.Left || gesture is not null) return;
        insertionPoint = ToWorld(point);
        if (plan is not null && !IsInsidePlan(insertionPoint.Value)) return;
        if (card is null)
        {
            Focus();
            var selection = ctrl ? selected.ToArray() : [];
            if (!ctrl) SetSelection([]);
            e.Handled = Begin(GestureKind.Marquee, e.ChangedButton, point, selection: selection);
            return;
        }
        var button = FindAncestor<ButtonBase>(source);
        if ((button is not null && !card.UsesDirectDrag) || FindAncestor<Hyperlink>(source) is not null) return;
        if (journal && card.Item.Id == Guid.Empty)
        {
            SetSelection([]);
            return;
        }

        var edges = ctrl && card.HasImage ? ResizeEdges.None : EdgesAt(card, e.GetPosition(card));
        if (button is { IsEnabled: true } && !ctrl && edges == ResizeEdges.None && e.ClickCount == 2)
        {
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
            e.Handled = true;
            return;
        }
        var grip = card.Grip is { } header && FindAncestor<Border>(source, header) is not null;
        var dragWriting = card.Item.Id == Guid.Empty && Keyboard.Modifiers.HasFlag(ModifierKeys.Alt);
        if (edges == ResizeEdges.None && !grip && !dragWriting && IsTextInput(source))
        {
            if (card.Item.Id == Guid.Empty) SetSelection([]);
            else SetSelection([card.Item.Id]);
            return;
        }
        card.Focus();
        if (ctrl && edges == ResizeEdges.None)
        {
            if (IsSelected(card)) SetSelection(selected.Where(id => id != card.Item.Id));
            else Select(card.Item.Id, additive: true);
            e.Handled = true;
            return;
        }
        if (!IsSelected(card)) Select(card.Item.Id);
        var frames = edges == ResizeEdges.None ? ordered.Where(IsSelected).ToArray() : [card];
        e.Handled = Begin(edges == ResizeEdges.None ? GestureKind.Move : GestureKind.Resize, e.ChangedButton, point, edges, frames);
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        base.OnPreviewMouseMove(e);
        var point = e.GetPosition(this);
        if (gesture is not { } active)
        {
            Cursor = ink.IsHitTestVisible ? Cursors.Cross : null;
            if (ink.IsHitTestVisible) return;
            if (editable && FindAncestor<SpatialCard>(e.OriginalSource as DependencyObject) is { } card)
                Cursor = ResizeCursor(EdgesAt(card, e.GetPosition(card)));
            return;
        }
        lastPointer = point;
        UpdateGesture(active, point);
        e.Handled = true;
    }

    private void UpdateGesture(Gesture active, Point point)
    {
        var delta = point - active.Start;
        if (!dragging && active.Kind != GestureKind.Resize && Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        dragging = true;
        switch (active.Kind)
        {
            case GestureKind.Pan:
                SetView(Zoom, active.Pan + delta);
                break;
            case GestureKind.Marquee:
                var viewport = new Rect(active.Start, point);
                Canvas.SetLeft(marquee, viewport.Left);
                Canvas.SetTop(marquee, viewport.Top);
                marquee.Width = viewport.Width;
                marquee.Height = viewport.Height;
                marquee.Visibility = Visibility.Visible;
                var region = new Rect(ToWorld(viewport.TopLeft), ToWorld(viewport.BottomRight));
                SetSelection(active.Selection.Concat(ordered.Where(card => region.IntersectsWith(card.VisualBounds)).Select(card => card.Item.Id)));
                break;
            default:
                if (!double.IsFinite(delta.X) || !double.IsFinite(delta.Y)) return;
                foreach (var (card, bounds, visualBounds) in active.Frames)
                {
                    var isBody = card.Item.Id == Guid.Empty;
                    var resizeImage = active.Kind == GestureKind.Resize && card.HasImage;
                    var start = resizeImage ? new Rect(
                        Math.Min(visualBounds.X, SpatialLayout.MaxCoordinate), Math.Min(visualBounds.Y, SpatialLayout.MaxCoordinate),
                        visualBounds.Width, visualBounds.Height) : bounds;
                    var next = SpatialGeometry.Place(start, delta / Zoom, active.Edges,
                        isBody ? 220 : resizeImage ? 32 : 105, isBody ? 140 : resizeImage ? 32 : 62);
                    if (resizeImage && next == start)
                    {
                        if (card.ResizingImage) card.Position(bounds);
                    }
                    else if (next != card.DisplayBounds || resizeImage != card.ResizingImage)
                        card.Position(next, resizeImage);
                }
                break;
        }
    }

    protected override void OnPreviewMouseUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseUp(e);
        if (gesture is not { } active || active.Button != e.ChangedButton) return;
        lastPointer = e.GetPosition(this);
        UpdateGesture(active, lastPointer);
        EndGesture(commit: true);
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (e.OriginalSource == this) EndGesture(commit: false);
    }

    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        base.OnPreviewMouseWheel(e);
        if (journal || gesture is not null || ink.IsDrawing) return;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            ZoomAt(e.GetPosition(this), Math.Pow(ZoomStep, e.Delta / 120d));
        else if (plan is not null)
        {
            var amount = e.Delta / 2d;
            SetView(Zoom, pan + (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)
                ? new Vector(amount, 0) : new Vector(0, amount)));
        }
        else return;
        e.Handled = true;
    }

    protected override void OnContextMenuOpening(ContextMenuEventArgs e)
    {
        base.OnContextMenuOpening(e);
        if (!editable || ink.IsHitTestVisible || e.Handled || gesture is not null || e.Source == openMenu) return;
        var source = e.OriginalSource as DependencyObject;
        var card = FindAncestor<SpatialCard>(source) ?? Keyboard.FocusedElement as SpatialCard;
        if (IsTextInput(source)) return;
        e.Handled = true;
        if (card is not null)
        {
            if (!IsSelected(card)) Select(card.Item.Id);
            OpenMenu(buildMenu?.Invoke(card.Item), card, e.CursorLeft >= 0);
        }
        else
        {
            insertionPoint = ToWorld(Mouse.GetPosition(this));
            OpenMenu(BuildBackgroundMenu?.Invoke(), this, e.CursorLeft >= 0);
        }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Key == Key.Escape && gesture is not null)
        {
            EndGesture(commit: false);
            e.Handled = true;
            return;
        }
        if (IsEditingText || e.Handled) return;
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (!journal && (e.Key is Key.Add or Key.OemPlus or Key.Subtract or Key.OemMinus) && ctrl)
        {
            ZoomBy(e.Key is Key.Add or Key.OemPlus ? ZoomStep : 1 / ZoomStep);
            e.Handled = true;
            return;
        }
        if (!editable || ink.IsKeyboardFocusWithin) return;
        if (e.Key == Key.Enter && Keyboard.FocusedElement is SpatialCard { UsesDirectDrag: true } selectedCard &&
            FindCardButton(selectedCard.Content) is { IsEnabled: true } action)
        {
            action.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, action));
            e.Handled = true;
            return;
        }
        if (ctrl)
        {
            switch (e.Key)
            {
                case Key.A: SetSelection(ordered.Where(card => !journal || card.Item.Id != Guid.Empty).Select(card => card.Item.Id)); break;
                case Key.C: CopyRequested?.Invoke(); break;
                case Key.V: PasteRequested?.Invoke(); break;
                case Key.D: DuplicateRequested?.Invoke(); break;
                default: return;
            }
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Delete && selected.Count > 0)
        {
            DeleteSelection();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && selected.Count > 0)
        {
            SetSelection([]);
            e.Handled = true;
            return;
        }
        var direction = e.Key switch
        {
            Key.Left => new Vector(-1, 0), Key.Right => new Vector(1, 0),
            Key.Up => new Vector(0, -1), Key.Down => new Vector(0, 1), _ => default
        };
        if (direction.LengthSquared == 0 || selected.Count == 0 || Keyboard.FocusedElement is ButtonBase) return;
        var step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 12 : 1;
        var group = ordered.Where(IsSelected).ToArray();
        foreach (var card in group)
            card.Position(SpatialGeometry.Place(card.DisplayBounds, direction * step, ResizeEdges.None, 1, 1));
        CommitBounds(group);
        e.Handled = true;
    }

    private bool Begin(GestureKind kind, MouseButton button, Point point, ResizeEdges edges = ResizeEdges.None,
        SpatialCard[]? frames = null, Guid[]? selection = null)
    {
        if (!CaptureMouse()) return false;
        StopViewAnimation();
        gesture = new(kind, button, point, pan, edges,
            frames?.Select(card => (card, card.DisplayBounds, card.VisualBounds)).ToArray() ?? [], selection ?? []);
        if (kind == GestureKind.Pan) fitPlanWidth = false;
        dragging = false;
        lastPointer = point;
        if (kind is GestureKind.Move or GestureKind.Resize)
        {
            edgeScrollTimer ??= new System.Windows.Threading.DispatcherTimer(
                TimeSpan.FromMilliseconds(32), System.Windows.Threading.DispatcherPriority.Input, ScrollAtEdge, Dispatcher);
            edgeScrollTimer.Start();
        }
        Cursor = kind == GestureKind.Resize ? ResizeCursor(edges) : kind == GestureKind.Marquee ? Cursors.Cross : Cursors.SizeAll;
        return true;
    }

    private void EndGesture(bool commit)
    {
        if (gesture is not { } active) return;
        gesture = null;
        dragging = false;
        edgeScrollTimer?.Stop();
        marquee.Visibility = Visibility.Collapsed;
        Cursor = ink.IsHitTestVisible ? Cursors.Cross : null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (active.Kind is GestureKind.Move or GestureKind.Resize)
        {
            if (commit) CommitBounds(active.Frames.Select(frame => frame.Card));
            else foreach (var (card, bounds, _) in active.Frames) card.Position(bounds);
            ObjectGestureEnded?.Invoke();
        }
        else if (!commit && active.Kind == GestureKind.Pan) SetView(Zoom, active.Pan);
        else if (!commit && active.Kind == GestureKind.Marquee) SetSelection(active.Selection);
    }

    private void ScrollAtEdge(object? sender, EventArgs e)
    {
        if (gesture is not { } active || !dragging) return;
        if (journal)
        {
            if (ScrollJournalAtEdge?.Invoke(lastPointer) == true) UpdateGesture(active, Mouse.GetPosition(this));
            return;
        }
        var offset = EdgeScroll(lastPointer, RenderSize);
        if (offset.LengthSquared == 0) return;
        SetView(Zoom, pan - offset);
        var origin = active with { Start = active.Start - offset };
        gesture = origin;
        UpdateGesture(origin, lastPointer);
    }

    internal static Vector EdgeScroll(Point point, Size viewport)
    {
        static double Step(double position, double length)
        {
            const double margin = 28;
            if (position < margin) return Math.Clamp((position - margin) * .3, -24, 0);
            return Math.Clamp((position - length + margin) * .3, 0, 24);
        }
        return new Vector(Step(point.X, viewport.Width), Step(point.Y, viewport.Height));
    }

    private ResizeEdges EdgesAt(SpatialCard card, Point point)
    {
        if ((!card.HasImage && !IsSelected(card)) || (journal && card.Item.Id == Guid.Empty)) return ResizeEdges.None;
        var pad = Math.Min((card.HasImage ? 10 : 7) / Zoom, Math.Min(card.ActualWidth, card.ActualHeight) / 4);
        var x = point.X <= pad ? ResizeEdges.Left : point.X >= card.ActualWidth - pad ? ResizeEdges.Right : ResizeEdges.None;
        var y = point.Y <= pad ? ResizeEdges.Top : point.Y >= card.ActualHeight - pad ? ResizeEdges.Bottom : ResizeEdges.None;
        return x | y;
    }

    private static Cursor? ResizeCursor(ResizeEdges edges) => edges switch
    {
        ResizeEdges.Left or ResizeEdges.Right => Cursors.SizeWE,
        ResizeEdges.Top or ResizeEdges.Bottom => Cursors.SizeNS,
        (ResizeEdges.Top | ResizeEdges.Left) or (ResizeEdges.Bottom | ResizeEdges.Right) => Cursors.SizeNWSE,
        (ResizeEdges.Top | ResizeEdges.Right) or (ResizeEdges.Bottom | ResizeEdges.Left) => Cursors.SizeNESW,
        _ => null
    };

    private void ShowCardActions(SpatialCard card)
    {
        if (!IsSelected(card)) Select(card.Item.Id);
        OpenMenu(buildMenu?.Invoke(card.Item), card.Actions is { } actions ? actions : card, atPointer: false);
    }

    internal Action<ContextMenu, FrameworkElement, Point?>? PlaceMenu { get; set; }

    private void OpenMenu(ContextMenu? menu, FrameworkElement anchor, bool atPointer)
    {
        if (openMenu is not null) openMenu.IsOpen = false;
        openMenu = menu;
        if (menu is null) return;
        if (PlaceMenu is { } place)
            place(menu, anchor, atPointer ? anchor.PointToScreen(Mouse.GetPosition(anchor)) : null);
        else
        {
            menu.PlacementTarget = anchor;
            menu.Placement = atPointer ? PlacementMode.MousePoint : PlacementMode.Bottom;
        }
        menu.IsOpen = true;
    }

    private static bool IsTextInput(DependencyObject? source) => FindAncestor<TextBoxBase>(source) is not null;

    private static Button? FindCardButton(FrameworkElement? content) => content switch
    {
        Button button => button,
        Border { Child: FrameworkElement child } => FindCardButton(child),
        ScrollViewer { Content: FrameworkElement child } => FindCardButton(child),
        _ => null
    };

    private static T? FindAncestor<T>(DependencyObject? source, T? match = null) where T : DependencyObject
    {
        for (var item = source; item is not null; item = item switch
             {
                 Visual => VisualTreeHelper.GetParent(item),
                 FrameworkContentElement content => content.Parent,
                 _ => LogicalTreeHelper.GetParent(item)
             })
            if (item is T found && (match is null || found == match)) return found;
        return null;
    }
}
