using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace Foldwell.Views;

internal static class SpatialTextFlow
{
    private static readonly DependencyProperty LayoutOnlyProperty =
        DependencyProperty.RegisterAttached("LayoutOnly", typeof(bool), typeof(SpatialTextFlow));
    private static readonly DependencyProperty WrapStateProperty =
        DependencyProperty.RegisterAttached("WrapState", typeof(WrapState), typeof(SpatialTextFlow));

    private sealed record WrapState(Rect[] Bands, double StartX, double StartY, double Width, double LineHeight)
    {
        public bool TextChanged { get; set; }
    }

    internal static bool IsLayoutOnly(DependencyObject element) => (bool)element.GetValue(LayoutOnlyProperty);

    internal static void Invalidate(FlowDocument document)
    {
        if (document.GetValue(WrapStateProperty) is WrapState state) state.TextChanged = true;
    }

    internal static bool Apply(RichTextBox editor, IReadOnlyList<Rect> objects, bool page = false)
    {
        var document = editor.Document;
        var state = document.GetValue(WrapStateProperty) as WrapState;
        if (state is null && objects.Count == 0) return false;
        if (objects.Count > 0 && (!editor.IsVisible || editor.ActualWidth < 80)) return false;

        var padding = document.PagePadding;
        var startX = editor.Padding.Left + padding.Left;
        var startY = editor.Padding.Top + padding.Top;
        var innerWidth = page || editor.ViewportWidth <= 0 ? editor.ActualWidth : editor.ViewportWidth;
        var width = Math.Max(1, innerWidth - startX - padding.Right - editor.Padding.Right);
        var lineHeight = double.IsFinite(document.LineHeight) ? document.LineHeight : document.FontSize * 1.55;
        var bands = SpatialGeometry.WrapBands(objects, new Vector(startX, startY), width,
            Math.Max(124, document.FontSize * 8.5), lineHeight);
        if (state is { TextChanged: false } && state.Width == width && state.LineHeight == lineHeight &&
            state.StartX == startX && state.StartY == startY && state.Bands.AsSpan().SequenceEqual(bands))
            return false;
        document.SetValue(WrapStateProperty, new WrapState(bands, startX, startY, width, lineHeight));
        if (state is null && bands.Length == 0) return false;

        var previous = state is null ? [] : document.Blocks.SelectMany(Floaters).ToArray();
        editor.BeginChange();
        try
        {
            foreach (var floater in previous)
            {
                if (floater.Parent is Paragraph paragraph) paragraph.Inlines.Remove(floater);
                else if (floater.Parent is Span span) span.Inlines.Remove(floater);
            }
        }
        finally { editor.EndChange(); }
        if (bands.Length == 0) return previous.Length != 0;
        editor.UpdateLayout();
        var first = document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
        var end = document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
        if (first.CompareTo(end) >= 0) return previous.Length != 0;
        foreach (var band in bands)
        {
            var scroll = editor.VerticalOffset;
            var y = startY + band.Top;
            var target = Math.Max(startY, y - lineHeight);
            var endRect = end.GetCharacterRect(LogicalDirection.Backward);
            if (!endRect.IsEmpty && target > endRect.Bottom + scroll + 1) break;
            var near = PositionAtY(editor, first, end, target, startX + width * .45);
            var line = near?.GetLineStartPosition(0);
            if (line?.Paragraph is not { } owner) continue;
            var rect = line.GetCharacterRect(LogicalDirection.Forward);
            var lineTop = rect.IsEmpty ? band.Top : Math.Max(0, rect.Top + editor.VerticalOffset - startY);
            if (startY + lineTop > target && line.GetLineStartPosition(-1) is { Paragraph: { } earlier } prior)
            {
                line = prior;
                owner = earlier;
                rect = line.GetCharacterRect(LogicalDirection.Forward);
                if (!rect.IsEmpty) lineTop = Math.Max(0, rect.Top + editor.VerticalOffset - startY);
            }
            var spacerHeight = Math.Max(1, band.Bottom - Math.Min(band.Top, lineTop));
            var spacer = new Border { Height = spacerHeight, IsHitTestVisible = false, Focusable = false };
            var floater = new Floater(new BlockUIContainer(spacer) { Margin = new Thickness(0) })
            {
                Width = Math.Clamp(band.Width, 1, width),
                HorizontalAlignment = band.Left <= .5 ? HorizontalAlignment.Left : HorizontalAlignment.Right,
                Padding = new Thickness(0),
                Margin = new Thickness(0),
                IsEnabled = false
            };
            floater.SetValue(LayoutOnlyProperty, true);
            if (!InsertBeforeLine(owner, line, floater)) continue;
            editor.UpdateLayout();
        }
        return true;
    }

    private static TextPointer? PositionAtY(RichTextBox editor, TextPointer first, TextPointer last, double target, double probeX)
    {
        var scroll = editor.VerticalOffset;
        var localY = target - scroll;
        if (localY >= 0 && localY < editor.ActualHeight &&
            editor.GetPositionFromPoint(new Point(probeX, localY), snapToText: true) is { } hit)
            return hit;

        // A zoomed writing block may have its own scroll offset. Locate a line in
        // document coordinates even when that part of the block is off screen.
        var low = 0;
        var high = first.GetOffsetToPosition(last);
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            var point = first.GetPositionAtOffset(middle, LogicalDirection.Forward)!;
            var rect = point.GetCharacterRect(LogicalDirection.Forward);
            if (!rect.IsEmpty && rect.Bottom + scroll <= target) low = middle + 1;
            else high = middle;
        }
        return first.GetPositionAtOffset(low, LogicalDirection.Forward)?.GetInsertionPosition(LogicalDirection.Forward);
    }

    private static bool InsertBeforeLine(Paragraph paragraph, TextPointer line, Floater floater)
    {
        for (var parent = line.Parent as FrameworkContentElement; parent is Inline inline; parent = inline.Parent as FrameworkContentElement)
        {
            if (inline is Hyperlink hyperlink)
            {
                if (hyperlink.Parent is Paragraph root) root.Inlines.InsertBefore(hyperlink, floater);
                else if (hyperlink.Parent is Span span) span.Inlines.InsertBefore(hyperlink, floater);
                else return false;
                return true;
            }
        }
        if (line.CompareTo(paragraph.ContentStart) <= 0)
        {
            if (paragraph.Inlines.FirstInline is { } first) paragraph.Inlines.InsertBefore(first, floater);
            else paragraph.Inlines.Add(floater);
            return true;
        }
        try
        {
            var placeholder = new Run("", line);
            if (placeholder.Parent is Paragraph root)
            {
                root.Inlines.InsertBefore(placeholder, floater);
                root.Inlines.Remove(placeholder);
                return true;
            }
            if (placeholder.Parent is Span span)
            {
                span.Inlines.InsertBefore(placeholder, floater);
                span.Inlines.Remove(placeholder);
                return true;
            }
        }
        catch (ArgumentException) { }
        return false;
    }

    private static IEnumerable<Floater> Floaters(Block block) => block switch
    {
        Paragraph paragraph => paragraph.Inlines.SelectMany(Floaters),
        Section section => section.Blocks.SelectMany(Floaters),
        List list => list.ListItems.SelectMany(item => item.Blocks.SelectMany(Floaters)),
        Table table => table.RowGroups.SelectMany(group => group.Rows)
            .SelectMany(row => row.Cells).SelectMany(cell => cell.Blocks.SelectMany(Floaters)),
        _ => []
    };

    private static IEnumerable<Floater> Floaters(Inline inline) => inline switch
    {
        Floater floater when IsLayoutOnly(floater) => [floater],
        Span span => span.Inlines.SelectMany(Floaters),
        _ => []
    };
}
