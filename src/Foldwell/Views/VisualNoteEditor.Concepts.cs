using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace Foldwell.Views;

public sealed partial class VisualNoteEditor
{
    private ConceptMark[] conceptMarks = [];
    private AdornerLayer? conceptLayer;
    private ConceptAdorner? conceptAdorner;

    internal void ShowConceptMarks(ConceptMark[] marks)
    {
        conceptMarks = marks;
        InvalidateConceptAdorner();
    }

    private void InvalidateConceptAdorner()
    {
        if (conceptMarks.Length == 0 || !IsVisible)
        {
            DetachConceptAdorner();
            return;
        }
        if (conceptAdorner is null && AdornerLayer.GetAdornerLayer(this) is { } layer)
        {
            conceptLayer = layer;
            conceptAdorner = new ConceptAdorner(this);
            layer.Add(conceptAdorner);
        }
        conceptAdorner?.InvalidateVisual();
    }

    private void DetachConceptAdorner()
    {
        if (conceptAdorner is not null) conceptLayer?.Remove(conceptAdorner);
        conceptAdorner = null;
        conceptLayer = null;
    }

    private sealed class ConceptAdorner(VisualNoteEditor editor) : Adorner(editor)
    {
        protected override void OnInitialized(EventArgs e)
        {
            base.OnInitialized(e);
            IsHitTestVisible = false;
        }

        protected override void OnRender(DrawingContext drawing)
        {
            if (!editor.IsArrangeValid || editor.ActualWidth <= 0 || editor.ActualHeight <= 0) return;
            var first = editor.SourceOffset(editor.GetPositionFromPoint(new Point(0, 0), snapToText: true));
            var last = editor.SourceOffset(editor.GetPositionFromPoint(
                new Point(editor.ActualWidth, editor.ActualHeight), snapToText: true));
            var accent = ConceptDecorations.Pen((Brush)editor.FindResource("Accent"), true);
            var muted = ConceptDecorations.Pen((Brush)editor.FindResource("Muted"), false);
            drawing.PushClip(new RectangleGeometry(new Rect(editor.RenderSize)));
            foreach (var mark in editor.conceptMarks)
            {
                if (mark.Start > last) break;
                if (mark.End <= first || mark.End > editor.Markdown.Length) continue;
                var start = editor.SourcePosition(mark.Start);
                var end = editor.SourcePosition(mark.End);
                if (!start.HasValidLayout || !end.HasValidLayout) continue;
                var pen = mark.Confirmed ? accent : muted;
                while (start.CompareTo(end) < 0)
                {
                    var nextLine = start.GetLineStartPosition(1);
                    var stop = nextLine is not null && nextLine.CompareTo(end) < 0 ? nextLine : end;
                    var left = start.GetCharacterRect(LogicalDirection.Forward);
                    var right = stop.GetCharacterRect(LogicalDirection.Backward);
                    if (!left.IsEmpty && !right.IsEmpty && Math.Abs(left.X - right.X) >= 1)
                        drawing.DrawLine(pen, new Point(left.X, left.Bottom - 1), new Point(right.X, left.Bottom - 1));
                    if (start.CompareTo(stop) >= 0) break;
                    start = stop;
                }
            }
            drawing.Pop();
        }
    }
}
