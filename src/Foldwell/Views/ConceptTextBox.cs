using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace Foldwell.Views;

internal readonly record struct ConceptMark(int Start, int Length, bool Confirmed)
{
    public int End => Start + Length;
}

public sealed class ConceptTextBox : TextBox
{
    private ConceptMark[] marks = [];
    private AdornerLayer? layer;
    private HighlightAdorner? highlights;

    public ConceptTextBox()
    {
        SetResourceReference(StyleProperty, typeof(TextBox));
        Loaded += (_, _) => UpdateAdorner();
        Unloaded += (_, _) => RemoveAdorner();
        IsVisibleChanged += (_, _) => UpdateAdorner();
        SizeChanged += (_, _) => highlights?.InvalidateVisual();
        AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => highlights?.InvalidateVisual()));
    }

    internal void ShowConceptMarks(ConceptMark[] value)
    {
        marks = value;
        UpdateAdorner();
    }

    protected override void OnTextChanged(TextChangedEventArgs e)
    {
        ShowConceptMarks([]);
        base.OnTextChanged(e);
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == FontSizeProperty || e.Property == FontFamilyProperty || e.Property == PaddingProperty)
            highlights?.InvalidateVisual();
    }

    private void UpdateAdorner()
    {
        if (marks.Length == 0 || !IsVisible)
        {
            RemoveAdorner();
            return;
        }
        if (highlights is null && AdornerLayer.GetAdornerLayer(this) is { } parent)
        {
            layer = parent;
            highlights = new HighlightAdorner(this);
            layer.Add(highlights);
        }
        highlights?.InvalidateVisual();
    }

    private void RemoveAdorner()
    {
        if (highlights is not null) layer?.Remove(highlights);
        highlights = null;
        layer = null;
    }

    private sealed class HighlightAdorner : Adorner
    {
        private readonly ConceptTextBox textBox;

        internal HighlightAdorner(ConceptTextBox textBox) : base(textBox)
        {
            this.textBox = textBox;
            IsHitTestVisible = false;
        }

        protected override void OnRender(DrawingContext context)
        {
            var first = textBox.GetFirstVisibleLineIndex();
            var last = textBox.GetLastVisibleLineIndex();
            if (first < 0 || last < first || textBox.ActualWidth <= 0 || textBox.ActualHeight <= 0)
                return;
            var visibleStart = textBox.GetCharacterIndexFromLineIndex(first);
            var text = textBox.Text;
            var visibleEnd = last + 1 < textBox.LineCount ? textBox.GetCharacterIndexFromLineIndex(last + 1) : text.Length;
            var accepted = ConceptDecorations.Pen((Brush)textBox.FindResource("Accent"), true);
            var suggested = ConceptDecorations.Pen((Brush)textBox.FindResource("Muted"), false);
            context.PushClip(new RectangleGeometry(new Rect(0, 0, textBox.ActualWidth, textBox.ActualHeight)));
            foreach (var mark in textBox.marks)
            {
                if (mark.Start >= visibleEnd) break;
                if (mark.End <= visibleStart) continue;
                var begin = Math.Max(mark.Start, visibleStart);
                var end = Math.Min(mark.End, visibleEnd);
                var line = textBox.GetLineIndexFromCharacterIndex(begin);
                while (begin < end && line >= first && line <= last)
                {
                    var lineEnd = line < last ? Math.Min(end, textBox.GetCharacterIndexFromLineIndex(line + 1)) : end;
                    var lastGlyph = lineEnd - 1;
                    while (lastGlyph >= begin && char.IsWhiteSpace(text[lastGlyph])) lastGlyph--;
                    if (lastGlyph >= begin)
                    {
                        var left = textBox.GetRectFromCharacterIndex(begin, trailingEdge: false);
                        var right = textBox.GetRectFromCharacterIndex(lastGlyph, trailingEdge: true);
                        if (!left.IsEmpty && !right.IsEmpty && Math.Abs(left.X - right.X) >= 1)
                            context.DrawLine(mark.Confirmed ? accepted : suggested, new Point(left.X, left.Bottom - 1),
                                new Point(right.X, left.Bottom - 1));
                    }
                    begin = lineEnd;
                    line++;
                }
            }
            context.Pop();
        }
    }
}

internal static class ConceptDecorations
{
    internal static Pen Pen(Brush brush, bool confirmed)
    {
        var pen = new Pen(brush, confirmed ? 1.45 : 1.1);
        if (!confirmed)
        {
            pen.DashStyle = DashStyles.Dot;
            pen.DashCap = PenLineCap.Round;
        }
        if (pen.CanFreeze) pen.Freeze();
        return pen;
    }

    internal static void MarkDocument(FlowDocument document, Func<string, ConceptMark[]> getMarks, Brush accent, Brush muted)
    {
        var text = new System.Text.StringBuilder();
        var segments = new List<(int Start, int End, TextPointer Pointer)>();
        for (var cursor = document.ContentStart; cursor is not null && cursor.CompareTo(document.ContentEnd) < 0;
             cursor = cursor.GetNextContextPosition(LogicalDirection.Forward))
        {
            var kind = cursor.GetPointerContext(LogicalDirection.Forward);
            if (kind == TextPointerContext.Text)
            {
                var run = cursor.GetTextInRun(LogicalDirection.Forward);
                segments.Add((text.Length, text.Length + run.Length, cursor));
                text.Append(run);
            }
            else if (kind == TextPointerContext.ElementStart &&
                cursor.GetAdjacentElement(LogicalDirection.Forward) is Block or InlineUIContainer)
                text.Append('\0');
            else if (kind == TextPointerContext.ElementStart && cursor.GetAdjacentElement(LogicalDirection.Forward) is LineBreak)
                text.Append('\n');
        }

        var confirmed = Underline(accent, true);
        var suggested = Underline(muted, false);
        var ranges = new List<(TextPointer Start, TextPointer End, bool Confirmed)>();
        var first = 0;
        foreach (var mark in getMarks(text.ToString()))
        {
            while (first < segments.Count && segments[first].End <= mark.Start) first++;
            for (var index = first; index < segments.Count && segments[index].Start < mark.End; index++)
            {
                var segment = segments[index];
                var start = segment.Pointer.GetPositionAtOffset(Math.Max(mark.Start, segment.Start) - segment.Start, LogicalDirection.Forward);
                var end = segment.Pointer.GetPositionAtOffset(Math.Min(mark.End, segment.End) - segment.Start, LogicalDirection.Backward);
                if (start is not null && end is not null) ranges.Add((start, end, mark.Confirmed));
            }
        }
        foreach (var range in ranges.OrderBy(item => item.Confirmed))
            new TextRange(range.Start, range.End).ApplyPropertyValue(Inline.TextDecorationsProperty,
                range.Confirmed ? confirmed : suggested);
    }

    private static TextDecorationCollection Underline(Brush brush, bool confirmed)
    {
        var decoration = new TextDecoration(TextDecorationLocation.Underline, Pen(brush, confirmed), 0,
            TextDecorationUnit.Pixel, TextDecorationUnit.Pixel);
        var collection = new TextDecorationCollection { decoration };
        collection.Freeze();
        return collection;
    }
}
