using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;
using Foldwell.Storage;

namespace Foldwell.Views;

internal sealed class PlanInkLayer : FrameworkElement
{
    private enum Pointer { None, Mouse, Stylus, Touch }
    private sealed record RenderedStroke(InkStroke Stroke, DrawingVisual Visual, StreamGeometry Geometry);
    private sealed record Change(InkStroke[] Before, InkStroke[] After);
    private readonly DrawingVisual preview = new();
    private readonly VisualCollection visuals;
    private readonly List<InkSample> samples = [];
    private readonly List<RenderedStroke> strokes = [];
    private readonly List<Change> undo = [];
    private readonly Stack<Change> redo = [];
    private InkStroke[]? beforeGesture;
    private bool loaded;
    private InkTool activeTool;
    private InkColor activeColor;
    private float activeWidth;
    private Pointer pointer;
    private TouchDevice? touch;
    private Rect page = Rect.Empty;
    private Vector origin;
    private bool previewQueued;
    private bool dark;
    private int sampleCount;

    internal PlanInkLayer()
    {
        visuals = new VisualCollection(this) { preview };
        ClipToBounds = true;
        Focusable = true;
        AutomationProperties.SetName(this, "Plan drawing canvas");
        AutomationProperties.SetAutomationId(this, "PlanInkCanvas");
        AutomationProperties.SetHelpText(this, "Draw with a mouse, pen, or touch. Escape cancels an unfinished stroke.");
        IsVisibleChanged += (_, _) => { if (!IsVisible) Finish(commit: false); };
        Unloaded += (_, _) => StopPreview();
    }

    internal event Action<InkStroke[]>? Changed;
    internal event Action? HistoryChanged;
    internal event Action? CapacityReached;
    internal InkTool Tool { get; set; }
    internal InkColor Color { get; set; }
    internal float WidthOfTool { get; set; } = 3;
    internal bool CanUndo => undo.Count > 0;
    internal bool CanRedo => redo.Count > 0;
    internal bool IsDrawing => pointer != Pointer.None;

    internal void Load(PlanDrawing? value)
    {
        Finish(commit: false);
        if (value is null && !loaded) return;
        loaded = value is not null;
        Apply(value?.Strokes ?? []);
        undo.Clear();
        redo.Clear();
        HistoryChanged?.Invoke();
    }

    internal void SetPage(Rect boundary, Vector pageOrigin)
    {
        if (page == boundary && origin == pageOrigin) return;
        page = boundary;
        origin = pageOrigin;
        var clip = new RectangleGeometry(new Rect(boundary.TopLeft - origin, boundary.Size));
        clip.Freeze();
        Clip = clip;
        foreach (var stroke in strokes) stroke.Visual.Offset = -origin;
        preview.Offset = -origin;
    }

    internal void SetDark(bool value)
    {
        if (dark == value) return;
        dark = value;
        foreach (var stroke in strokes) Paint(stroke.Visual, stroke.Geometry, stroke.Stroke.Color, stroke.Stroke.Tool);
    }

    internal void Cancel() => Finish(commit: false);

    internal void Undo()
    {
        if (IsDrawing || !CanUndo) return;
        var last = undo[^1];
        undo.RemoveAt(undo.Count - 1);
        redo.Push(last);
        Apply(last.Before);
        AnnounceChange();
    }

    internal void Redo()
    {
        if (IsDrawing || !redo.TryPop(out var change)) return;
        undo.Add(change);
        Apply(change.After);
        AnnounceChange();
    }

    protected override int VisualChildrenCount => visuals.Count;
    protected override Visual GetVisualChild(int index) => visuals[index];
    protected override void OnRender(DrawingContext context) =>
        context.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new PlanInkAutomationPeer(this);
    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters) =>
        page.Contains(hitTestParameters.HitPoint + origin) ? new PointHitTestResult(this, hitTestParameters.HitPoint) : null;

    private sealed class PlanInkAutomationPeer(PlanInkLayer owner) : System.Windows.Automation.Peers.FrameworkElementAutomationPeer(owner)
    {
        protected override System.Windows.Automation.Peers.AutomationControlType GetAutomationControlTypeCore() =>
            System.Windows.Automation.Peers.AutomationControlType.Pane;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (e.StylusDevice is not null || !Start(Pointer.Mouse, e.GetPosition(this) + origin)) return;
        if (!CaptureMouse()) Finish(commit: false);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (pointer != Pointer.Mouse) return;
        Add(e.GetPosition(this) + origin, 0.5f);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (pointer != Pointer.Mouse) return;
        Add(e.GetPosition(this) + origin, 0.5f);
        Finish(commit: true);
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (pointer == Pointer.Mouse) Finish(commit: false);
        base.OnLostMouseCapture(e);
    }

    protected override void OnStylusDown(StylusDownEventArgs e)
    {
        if (e.StylusDevice.TabletDevice.Type != TabletDeviceType.Stylus ||
            !Start(Pointer.Stylus, e.GetPosition(this) + origin, e.StylusDevice.Inverted ? InkTool.Eraser : null)) return;
        if (!CaptureStylus()) Finish(commit: false);
        else AddStylusPoints(e);
        e.Handled = true;
    }

    protected override void OnStylusMove(StylusEventArgs e)
    {
        if (pointer != Pointer.Stylus) return;
        AddStylusPoints(e);
        e.Handled = true;
    }

    protected override void OnStylusUp(StylusEventArgs e)
    {
        if (pointer != Pointer.Stylus) return;
        AddStylusPoints(e);
        Finish(commit: true);
        e.Handled = true;
    }

    protected override void OnLostStylusCapture(StylusEventArgs e)
    {
        if (pointer == Pointer.Stylus) Finish(commit: false);
        base.OnLostStylusCapture(e);
    }

    protected override void OnTouchDown(TouchEventArgs e)
    {
        if (!Start(Pointer.Touch, e.GetTouchPoint(this).Position + origin)) return;
        touch = e.TouchDevice;
        if (!CaptureTouch(touch)) Finish(commit: false);
        e.Handled = true;
    }

    protected override void OnTouchMove(TouchEventArgs e)
    {
        if (pointer != Pointer.Touch || touch != e.TouchDevice) return;
        foreach (var point in e.GetIntermediateTouchPoints(this)) Add(point.Position + origin, 0.5f);
        e.Handled = true;
    }

    protected override void OnTouchUp(TouchEventArgs e)
    {
        if (pointer != Pointer.Touch || touch != e.TouchDevice) return;
        Add(e.GetTouchPoint(this).Position + origin, 0.5f);
        Finish(commit: true);
        e.Handled = true;
    }

    protected override void OnLostTouchCapture(TouchEventArgs e)
    {
        if (pointer == Pointer.Touch && touch == e.TouchDevice) Finish(commit: false);
        base.OnLostTouchCapture(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && IsDrawing) Finish(commit: false);
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Z) Undo();
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Y) Redo();
        else if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.Z) Redo();
        else { base.OnKeyDown(e); return; }
        e.Handled = true;
    }

    private bool Start(Pointer device, Point point, InkTool? overrideTool = null)
    {
        if (!loaded || IsDrawing || !page.Contains(point) || Keyboard.IsKeyDown(Key.Space)) return false;
        activeTool = overrideTool ?? Tool;
        if (activeTool != InkTool.Eraser && (strokes.Count >= PlanDrawing.MaxStrokes || sampleCount >= PlanDrawing.MaxSamples))
        {
            CapacityReached?.Invoke();
            return false;
        }
        Focus();
        pointer = device;
        activeColor = Color;
        activeWidth = WidthOfTool;
        if (activeTool == InkTool.Eraser) beforeGesture = Snapshot();
        if (device != Pointer.Stylus) Add(point, 0.5f);
        return true;
    }

    private void AddStylusPoints(StylusEventArgs e)
    {
        foreach (var point in e.GetStylusPoints(this)) Add(new Point(point.X, point.Y) + origin, point.PressureFactor);
    }

    private void Add(Point point, float pressure)
    {
        var limit = Math.Min(PlanDrawing.MaxSamplesPerStroke, PlanDrawing.MaxSamples - sampleCount);
        if (activeTool != InkTool.Eraser && samples.Count >= limit) return;
        InkSample? previous = samples.Count == 0 ? null : samples[^1];
        if (!PlanInk.TrySample(point, pressure, previous, page, out var sample)) return;
        if (activeTool == InkTool.Eraser)
        {
            var from = previous ?? sample;
            Erase(new Point(from.X, from.Y), new Point(sample.X, sample.Y));
            samples.Clear();
        }
        samples.Add(sample);
        if (activeTool == InkTool.Eraser || previewQueued) return;
        previewQueued = true;
        CompositionTarget.Rendering += RedrawPreview;
    }

    private void Erase(Point from, Point to)
    {
        const float radius = 9;
        var range = new Rect(from, to);
        range.Inflate(radius, radius);
        for (var i = strokes.Count - 1; i >= 0; i--)
        {
            var stroke = strokes[i];
            if (!range.IntersectsWith(stroke.Geometry.Bounds) || !PlanInk.Hit(stroke.Stroke, from, to, radius)) continue;
            sampleCount -= stroke.Stroke.Points.Length;
            visuals.RemoveAt(i);
            strokes.RemoveAt(i);
        }
    }

    private void Finish(bool commit)
    {
        if (!IsDrawing) return;
        var device = pointer;
        pointer = Pointer.None;
        if (device == Pointer.Mouse && IsMouseCaptured) ReleaseMouseCapture();
        if (device == Pointer.Stylus && IsStylusCaptured) ReleaseStylusCapture();
        if (device == Pointer.Touch && touch is { } contact) ReleaseTouchCapture(contact);
        touch = null;
        StopPreview();
        using (preview.RenderOpen()) { }
        InkStroke[]? before = beforeGesture;
        beforeGesture = null;
        if (!commit && before is not null) Apply(before);
        if (commit && activeTool != InkTool.Eraser && samples.Count > 0)
        {
            before = Snapshot();
            Insert(new InkStroke(activeTool, activeColor, activeWidth, samples.ToArray()));
        }
        samples.Clear();
        if (!commit || before is null || before.Length == strokes.Count) return;
        var after = Snapshot();
        undo.Add(new Change(before, after));
        if (undo.Count > 80) undo.RemoveAt(0);
        redo.Clear();
        Changed?.Invoke(after);
        HistoryChanged?.Invoke();
    }

    private void RedrawPreview(object? sender, EventArgs e)
    {
        StopPreview();
        if (IsDrawing && samples.Count != 0)
            Paint(preview, PlanInk.Outline(CollectionsMarshal.AsSpan(samples), activeWidth, activeTool), activeColor, activeTool);
    }

    private void StopPreview()
    {
        if (!previewQueued) return;
        CompositionTarget.Rendering -= RedrawPreview;
        previewQueued = false;
    }

    private void Apply(InkStroke[] value)
    {
        var retained = new Dictionary<InkStroke, RenderedStroke>(ReferenceEqualityComparer.Instance);
        foreach (var stroke in strokes) retained.TryAdd(stroke.Stroke, stroke);
        visuals.Clear();
        strokes.Clear();
        visuals.Add(preview);
        sampleCount = 0;
        foreach (var stroke in value)
            if (retained.Remove(stroke, out var existing)) Insert(existing);
            else Insert(stroke);
    }

    private void Insert(InkStroke stroke)
    {
        var visual = new DrawingVisual();
        var geometry = PlanInk.Outline(stroke.Points, stroke.Width, stroke.Tool);
        Paint(visual, geometry, stroke.Color, stroke.Tool);
        Insert(new RenderedStroke(stroke, visual, geometry));
    }

    private void Insert(RenderedStroke stroke)
    {
        stroke.Visual.Offset = -origin;
        visuals.Insert(strokes.Count, stroke.Visual);
        strokes.Add(stroke);
        sampleCount += stroke.Stroke.Points.Length;
    }

    private void Paint(DrawingVisual target, Geometry geometry, InkColor color, InkTool tool)
    {
        using var context = target.RenderOpen();
        context.DrawGeometry(PlanInk.Brush(color, tool, dark), null, geometry);
    }

    private InkStroke[] Snapshot() => strokes.Select(stroke => stroke.Stroke).ToArray();

    private void AnnounceChange()
    {
        Changed?.Invoke(Snapshot());
        HistoryChanged?.Invoke();
    }
}
