using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Foldwell.Views;

internal enum GraphNodeKind { Note, Concept, Project, Recording, Transcript }
internal enum GraphEdgeKind { Note, Context, Confirmed, Related, Exact, Suggested }
internal readonly record struct GraphTarget(GraphNodeKind Kind, Guid Id);
internal sealed record GraphNode(GraphTarget Target, string Title, string Detail);
internal readonly record struct GraphEdge(GraphTarget From, GraphTarget To, GraphEdgeKind Kind);

public sealed class NoteGraph : Canvas
{
    private sealed record Vertex(GraphNode Node, Button Button, Shape Dot, TextBlock Label,
        TranslateTransform Offset, HashSet<int> Neighbors);

    private readonly List<Vertex> vertices = new();
    private (int A, int B, GraphEdgeKind Kind)[] edges = [];
    private Point[] positions = [];
    private Point[] screenPositions = [];
    private readonly DrawingGroup edgeDrawing = new();
    private Window? owner;
    private Brush? edgeBrush;
    private Brush? accentBrush;
    private Pen[] edgePens = [];
    private CancellationTokenSource? layout;
    private Point[]? animationFrom;
    private Point[]? animationTo;
    private readonly Stopwatch animation = new();
    private Action<GraphTarget>? open;
    private Vector pan;
    private double zoom = 1;
    private int active = -1;
    private int dragNode = -1;
    private Point pointerDown;
    private Point lastPointer;
    private bool dragging;
    private bool moved;
    private bool fitOnResize = true;

    public NoteGraph()
    {
        SetResourceReference(BackgroundProperty, "GraphBackground");
        ClipToBounds = true;
        Focusable = true;
        Cursor = Cursors.Arrow;
        AutomationProperties.SetName(this, "Knowledge graph");
        Loaded += (_, _) =>
        {
            if (Window.GetWindow(this) is { } window)
            {
                owner = window;
                window.Activated += OwnerStateChanged;
                window.Deactivated += OwnerStateChanged;
                window.StateChanged += OwnerStateChanged;
            }
            RefreshMotion();
        };
        SizeChanged += (_, _) => { if (fitOnResize) Fit(); else UpdateView(); };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) FinishAnimation();
            RefreshMotion();
        };
        IsEnabledChanged += (_, _) => RefreshMotion();
        Unloaded += (_, _) =>
        {
            if (owner is { } window)
            {
                window.Activated -= OwnerStateChanged;
                window.Deactivated -= OwnerStateChanged;
                window.StateChanged -= OwnerStateChanged;
                owner = null;
            }
            layout?.Cancel();
            FinishAnimation();
        };
    }

    internal async void ShowGraph(IReadOnlyList<GraphNode> nodes, IReadOnlyList<GraphEdge> links, Action<GraphTarget> navigate)
    {
        if (nodes.SequenceEqual(vertices.Select(vertex => vertex.Node)) &&
            links.SequenceEqual(edges.Select(edge => new GraphEdge(vertices[edge.A].Node.Target, vertices[edge.B].Node.Target, edge.Kind))))
        {
            open = navigate;
            DrawEdges();
            RefreshMotion();
            return;
        }

        layout?.Cancel();
        FinishAnimation();
        if (dragging)
        {
            dragging = false;
            dragNode = -1;
            ReleaseMouseCapture();
        }
        Children.Clear();
        vertices.Clear();
        active = -1;
        open = navigate;
        var index = nodes.Select((node, i) => (node.Target, i)).ToDictionary(item => item.Target, item => item.i);
        edges = links.Select(link => (index[link.From], index[link.To], link.Kind)).ToArray();
        var adjacent = nodes.Select(_ => new HashSet<int>()).ToArray();
        foreach (var (a, b, _) in edges)
        {
            adjacent[a].Add(b);
            adjacent[b].Add(a);
        }
        for (var i = 0; i < nodes.Count; i++)
            AddVertex(nodes[i], adjacent[i], i);
        var seeds = GraphLayout.Seeds(nodes.Count);
        var smallGraph = nodes.Count <= 48 && edges.Length <= 120;
        var layoutEdges = edges.Select(edge => (edge.A, edge.B)).ToArray();
        positions = seeds;
        screenPositions = new Point[nodes.Count];
        Fit();
        RefreshMotion();
        if (nodes.Count < 2)
            return;
        var request = new CancellationTokenSource();
        var token = request.Token;
        layout = request;
        try
        {
            var solved = await Task.Run(() => GraphLayout.Solve(seeds, layoutEdges, token), token).ConfigureAwait(false);
            await Dispatcher.InvokeAsync(() =>
            {
                if (layout != request || request.IsCancellationRequested || dragging || !fitOnResize) return;
                if (Motion.Enabled && IsVisible && IsEnabled && owner?.IsActive == true && nodes.Count <= 250)
                {
                    animationFrom = positions;
                    animationTo = solved;
                    positions = animationFrom.ToArray();
                    animation.Restart();
                    CompositionTarget.Rendering += AdvanceAnimation;
                    RefreshMotion();
                }
                else
                {
                    positions = solved;
                    Fit();
                }
            });
        }
        catch (OperationCanceledException) { }
        finally
        {
            try
            {
                await Dispatcher.InvokeAsync(() => { if (layout == request) layout = null; });
            }
            catch (OperationCanceledException) { }
            request.Dispose();
        }
    }

    private void AddVertex(GraphNode node, HashSet<int> neighbors, int index)
    {
        var dotSize = Math.Min(21, 11 + Math.Sqrt(neighbors.Count) * 2.6);
        Shape dot = node.Target.Kind switch
        {
            GraphNodeKind.Concept => new Polygon { Points = new PointCollection([new Point(5, 0), new Point(10, 5),
                new Point(5, 10), new Point(0, 5)]), Stretch = Stretch.Fill },
            GraphNodeKind.Project => new Rectangle { RadiusX = 2, RadiusY = 2 },
            GraphNodeKind.Transcript => new Rectangle { RadiusX = 1, RadiusY = 1 },
            _ => new Ellipse()
        };
        dot.Width = node.Target.Kind == GraphNodeKind.Transcript ? dotSize * .58 : dotSize;
        dot.Height = dotSize;
        dot.HorizontalAlignment = HorizontalAlignment.Center;
        if (node.Target.Kind == GraphNodeKind.Recording) dot.StrokeThickness = 2;
        ColorVertex(dot, node.Target.Kind, false);
        var label = new TextBlock
        {
            Text = node.Title, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 13, MaxWidth = 178,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 5, 0, 0)
        };
        var content = new StackPanel();
        content.Children.Add(dot);
        content.Children.Add(label);
        var offset = new TranslateTransform();
        var button = new Button
        {
            Content = content, MinHeight = 0, Padding = new Thickness(0), RenderTransform = offset,
            ToolTip = $"{node.Title}\n{node.Target.Kind} · {node.Detail}", Tag = index, Cursor = Cursors.Hand
        };
        button.SetResourceReference(StyleProperty, "GraphNodeButton");
        AutomationProperties.SetName(button, node.Target.Kind == GraphNodeKind.Note ? node.Title : $"{node.Target.Kind} · {node.Title}");
        button.Click += (_, _) => open?.Invoke(node.Target);
        button.MouseEnter += (_, _) => { if (!dragging) Highlight(index); };
        button.MouseLeave += (_, _) => { if (!dragging && !button.IsKeyboardFocused) Highlight(-1); };
        button.GotKeyboardFocus += (_, _) => Highlight(index);
        button.LostKeyboardFocus += (_, _) => { if (!button.IsMouseOver) Highlight(-1); };
        button.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        vertices.Add(new Vertex(node, button, dot, label, offset, neighbors));
        Children.Add(button);
    }

    private static void ColorVertex(Shape dot, GraphNodeKind kind, bool active) =>
        dot.SetResourceReference(kind == GraphNodeKind.Recording ? Shape.StrokeProperty : Shape.FillProperty,
            active || kind == GraphNodeKind.Concept ? "Accent" : "GraphNode");

    private void OwnerStateChanged(object? sender, EventArgs e)
    {
        if (owner is not { IsActive: true } || owner.WindowState == WindowState.Minimized) FinishAnimation();
        RefreshMotion();
    }

    internal void RefreshMotion()
    {
        if (!IsVisible || !Motion.Enabled)
            FinishAnimation(refreshMotion: false);
    }

    private void AdvanceAnimation(object? sender, EventArgs e)
    {
        if (animationFrom is null || animationTo is null)
            return;
        var t = Math.Clamp(animation.Elapsed.TotalMilliseconds / 300, 0, 1);
        if (t >= 1 || !Motion.Enabled)
        {
            FinishAnimation();
            Fit();
            return;
        }
        var ease = 1 - Math.Pow(1 - t, 3);
        for (var i = 0; i < positions.Length; i++)
            positions[i] = animationFrom[i] + (animationTo[i] - animationFrom[i]) * ease;
        Fit();
    }

    private void FinishAnimation(bool refreshMotion = true)
    {
        if (animationTo is null)
            return;
        CompositionTarget.Rendering -= AdvanceAnimation;
        positions = animationTo;
        animationFrom = animationTo = null;
        animation.Stop();
        UpdateView();
        if (refreshMotion) RefreshMotion();
    }

    internal void Fit()
    {
        fitOnResize = true;
        if (positions.Length == 0)
        {
            pan = default;
            zoom = 1;
            DrawEdges();
            return;
        }
        var left = positions.Min(p => p.X);
        var right = positions.Max(p => p.X);
        var top = positions.Min(p => p.Y);
        var bottom = positions.Max(p => p.Y);
        zoom = Math.Clamp(Math.Min((ActualWidth - 94) / Math.Max(100, right - left),
            (ActualHeight - 86) / Math.Max(100, bottom - top)), .075, 1.2);
        pan = new Vector(-(left + right) * zoom / 2, -(top + bottom) * zoom / 2);
        UpdateView();
    }

    private Point ToScreen(Point point) => new(ActualWidth / 2 + pan.X + point.X * zoom, ActualHeight / 2 + pan.Y + point.Y * zoom);

    private void UpdateView()
    {
        for (var i = 0; i < vertices.Count; i++)
        {
            var vertex = vertices[i];
            var showLabel = vertices.Count <= 22 || zoom > .56 || active == i;
            var labelState = showLabel ? Visibility.Visible : Visibility.Collapsed;
            if (vertex.Label.Visibility != labelState)
            {
                vertex.Label.Visibility = labelState;
                vertex.Button.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            }
        }
        MoveVertices();
    }

    private void MoveVertices()
    {
        for (var i = 0; i < vertices.Count; i++)
        {
            var vertex = vertices[i];
            var screen = ToScreen(positions[i]);
            screenPositions[i] = screen;
            vertex.Offset.X = screen.X - vertex.Button.DesiredSize.Width / 2;
            vertex.Offset.Y = screen.Y - vertex.Dot.Height / 2;
        }
        DrawEdges();
    }

    private void Highlight(int index)
    {
        if (active == index)
            return;
        active = index;
        for (var i = 0; i < vertices.Count; i++)
        {
            var vertex = vertices[i];
            vertex.Button.Opacity = index < 0 || i == index || vertices[index].Neighbors.Contains(i) ? 1 : .33;
            ColorVertex(vertex.Dot, vertex.Node.Target.Kind, i == index);
            SetZIndex(vertex.Button, i == index ? 2 : 0);
        }
        UpdateView();
        RefreshMotion();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        drawingContext.DrawDrawing(edgeDrawing);
    }

    private void DrawEdges()
    {
        if (edges.Length == 0 && edgeDrawing.Children.Count == 0) return;
        var neutral = (Brush)FindResource("GraphEdge");
        var accent = (Brush)FindResource("Accent");
        if (neutral != edgeBrush || accent != accentBrush)
        {
            edgeBrush = neutral;
            accentBrush = accent;
            edgePens = [new(neutral, 1), new(neutral, .8), new(accent, 1.45),
                new(accent, 1.15) { DashStyle = DashStyles.Dash }, new(accent, .85),
                new(accent, 1.05) { DashStyle = DashStyles.Dot, DashCap = PenLineCap.Round }];
            foreach (var pen in edgePens) pen.Freeze();
        }
        using var drawingContext = edgeDrawing.Open();
        foreach (var (a, b, kind) in edges)
        {
            var connected = a == active || b == active;
            var opacity = active >= 0 && !connected ? .26 : kind == GraphEdgeKind.Exact && !connected ? .64 : 1;
            var pen = edgePens[(int)(connected && kind is GraphEdgeKind.Note or GraphEdgeKind.Context ? GraphEdgeKind.Confirmed : kind)];
            if (opacity < 1) drawingContext.PushOpacity(opacity);
            drawingContext.DrawLine(pen, screenPositions[a], screenPositions[b]);
            if (opacity < 1) drawingContext.Pop();
        }
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonDown(e);
        FinishAnimation();
        dragNode = -1;
        for (var part = e.OriginalSource as DependencyObject; part is Visual && part != this; part = VisualTreeHelper.GetParent(part))
            if (part is Button { Tag: int index })
            {
                dragNode = index;
                break;
            }
        if (dragNode >= 0)
            vertices[dragNode].Button.Focus();
        else
            Focus();
        dragging = true;
        RefreshMotion();
        moved = false;
        pointerDown = lastPointer = e.GetPosition(this);
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!dragging)
            return;
        var pointer = e.GetPosition(this);
        if (!moved && (pointer - pointerDown).Length < 4)
            return;
        moved = true;
        fitOnResize = false;
        var delta = pointer - lastPointer;
        if (dragNode >= 0)
            positions[dragNode] += delta / zoom;
        else
            pan += delta;
        lastPointer = pointer;
        UpdateView();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!dragging)
            return;
        var selected = !moved && dragNode >= 0 ? vertices[dragNode].Node.Target : (GraphTarget?)null;
        dragging = false;
        ReleaseMouseCapture();
        if (selected is GraphTarget id)
            open?.Invoke(id);
        RefreshMotion();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        dragging = false;
        RefreshMotion();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        ZoomAt(e.GetPosition(this), Math.Pow(1.14, e.Delta / 120.0));
        e.Handled = true;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (Keyboard.Modifiers is not (ModifierKeys.None or ModifierKeys.Shift))
            return;
        var move = Keyboard.Modifiers == ModifierKeys.Shift ? 82 : 33;
        switch (e.Key)
        {
            case Key.Left: pan.X += move; break;
            case Key.Right: pan.X -= move; break;
            case Key.Up: pan.Y += move; break;
            case Key.Down: pan.Y -= move; break;
            case Key.Add:
            case Key.OemPlus: ZoomAt(new Point(ActualWidth / 2, ActualHeight / 2), 1.14); break;
            case Key.Subtract:
            case Key.OemMinus: ZoomAt(new Point(ActualWidth / 2, ActualHeight / 2), 1 / 1.14); break;
            case Key.Home: Fit(); e.Handled = true; return;
            default: return;
        }
        fitOnResize = false;
        UpdateView();
        e.Handled = true;
    }

    private void ZoomAt(Point anchor, double multiplier)
    {
        FinishAnimation();
        fitOnResize = false;
        var previous = zoom;
        zoom = Math.Clamp(zoom * multiplier, .06, 4);
        var offset = anchor - new Point(ActualWidth / 2, ActualHeight / 2);
        pan = offset + (pan - offset) * (zoom / previous);
        UpdateView();
    }
}
