using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Foldwell.Storage;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Inline = System.Windows.Documents.Inline;

namespace Foldwell.Views;

// Markdown owns the document. Text is directly editable, while a rendered attachment
// occupies one native inline object whose original Markdown travels with it.
public sealed partial class VisualNoteEditor : RichTextBox
{
    [Flags]
    private enum Format : byte { None = 0, Bold = 1, Italic = 2, Code = 4, Link = 8, Marker = 16, H1 = 32, H2 = 64, H3 = 128 }

    private sealed record Embedded(string Markdown, FrameworkElement Card);
    private static readonly DependencyProperty MarkupProperty = DependencyProperty.RegisterAttached(
        "Markup", typeof(Embedded), typeof(VisualNoteEditor));
    private SourceMap? map;
    private int[] extraReturns = [];
    private bool projecting;

    public VisualNoteEditor()
    {
        IsUndoEnabled = false;
#if MERCURY_FULL
        Loaded += (_, _) => InvalidateConceptAdorner();
        Unloaded += (_, _) => DetachConceptAdorner();
        SizeChanged += (_, _) => InvalidateConceptAdorner();
        IsVisibleChanged += (_, _) => InvalidateConceptAdorner();
        AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => InvalidateConceptAdorner()));
#endif
    }

    internal event Action<SourceEdit>? MarkdownChanged;
    internal string Markdown { get; private set; } = "";

    internal (int Start, int Length) SourceSelection
    {
        get
        {
            var start = SourceOffset(Selection.Start);
            return (start, Math.Max(0, SourceOffset(Selection.End) - start));
        }
    }

    internal void LoadMarkdown(string markdown, Func<NoteMedia, FrameworkElement?>? createMedia = null,
        Func<Guid, FrameworkElement?>? createAudio = null)
    {
        var document = new FlowDocument { PagePadding = new Thickness(0, 0, 8, 20), TextAlignment = TextAlignment.Left };
        document.SetResourceReference(TextElement.ForegroundProperty, "Ink");
        document.SetResourceReference(TextElement.FontFamilyProperty, "TextFont");
        MarkdownPreview.ApplyTextSize(document, FontSize);
        var paragraph = NewLine();
        var attachments = new List<(SourceSpan Span, LinkInline Link)>();
        var formats = new Format[markdown.Length];
        if (markdown.Length > 0)
        {
            var syntax = Knowledge.Parse(markdown);
            foreach (var item in syntax.Descendants())
            {
                var span = item.Span;
                if (span.Start < 0 || span.End >= markdown.Length || span.Length <= 0) continue;
                switch (item)
                {
                    case LinkInline link:
                        attachments.Add((span, link));
                        Mark(span, Format.Link);
                        break;
                    case WikiLink or AutolinkInline:
                        Mark(span, Format.Link);
                        break;
                    case HeadingBlock heading:
                        Mark(span, heading.Level switch { 1 => Format.H1, 2 => Format.H2, _ => Format.H3 });
                        var opening = span.Start;
                        while (opening <= span.End && markdown[opening] == '#') opening++;
                        Mark(new SourceSpan(span.Start, opening - 1), Format.Marker);
                        break;
                    case EmphasisInline emphasis:
                        Mark(span, emphasis.DelimiterCount == 2 ? Format.Bold : Format.Italic);
                        Mark(new SourceSpan(span.Start, span.Start + emphasis.DelimiterCount - 1), Format.Marker);
                        Mark(new SourceSpan(span.End - emphasis.DelimiterCount + 1, span.End), Format.Marker);
                        break;
                    case CodeBlock or CodeInline:
                        Mark(span, Format.Code);
                        break;
                }
            }
        }
        var offset = 0;
        foreach (var (span, link) in attachments.OrderBy(item => item.Span.Start))
        {
            if (span.Start < offset) continue;
            var flow = MediaFlow.Inline;
            FrameworkElement? card = null;
            if (Knowledge.LinkId(link.Url, Knowledge.AudioAttachmentKind) is Guid audio && !link.IsImage)
                card = createAudio?.Invoke(audio);
            else if (Knowledge.LinkId(link.Url, Knowledge.AudioTranscriptKind) is not null && !link.IsImage)
            {
                var label = new TextBlock { Text = string.Concat(link.Descendants<LiteralInline>().Select(literal => literal.Content.ToString())) };
                label.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
                card = label;
            }
            else if (NoteMedia.FromLink(link) is { Layout.Preview: true } media)
            {
                flow = media.Layout.Flow;
                card = createMedia?.Invoke(media);
            }
            if (card is null) continue;
            AddText(offset, span.Start);
            var embedded = MarkdownPreview.WrapMedia(card, flow);
            embedded.SetValue(MarkupProperty, new Embedded(markdown.Substring(span.Start, span.Length), card));
            paragraph.Inlines.Add(embedded);
            offset = span.End + 1;
        }
        AddText(offset, markdown.Length);

        var next = SourceMap.Capture(document);
        if (next.Text != NormalizeLines(markdown))
            throw new InvalidOperationException("This note could not be represented in the visual editor.");
        projecting = true;
        try
        {
            Markdown = markdown;
            extraReturns = CarriageReturns(markdown);
            map = next;
            Document = document;
#if MERCURY_FULL
            InvalidateConceptAdorner();
#endif
        }
        finally { projecting = false; }

        Paragraph NewLine()
        {
            var line = new Paragraph { Margin = new Thickness(0, 0, 0, 2) };
            document.Blocks.Add(line);
            return line;
        }

        void Mark(SourceSpan span, Format format)
        {
            for (var index = span.Start; index <= span.End && index < formats.Length; index++)
                formats[index] |= format;
        }

        void AddText(int begin, int end)
        {
            while (begin < end)
            {
                if (markdown[begin] is '\r' or '\n')
                {
                    if (markdown[begin++] == '\r' && begin < end && markdown[begin] == '\n') begin++;
                    paragraph = NewLine();
                    continue;
                }
                var format = formats[begin];
                var stop = begin + 1;
                while (stop < end && formats[stop] == format && markdown[stop] is not ('\r' or '\n')) stop++;
                var run = new Run(markdown[begin..stop]);
                if ((format & (Format.Bold | Format.H1 | Format.H2 | Format.H3)) != 0) run.FontWeight = FontWeights.SemiBold;
                if ((format & Format.Italic) != 0) run.FontStyle = FontStyles.Italic;
                if ((format & Format.Marker) != 0) run.SetResourceReference(TextElement.ForegroundProperty, "Muted");
                else if ((format & Format.Link) != 0) run.SetResourceReference(TextElement.ForegroundProperty, "Accent");
                if ((format & Format.Code) != 0) run.SetResourceReference(TextElement.FontFamilyProperty, "MonoFont");
                var headingSize = (format & Format.H1) != 0 ? "NoteHeadingSize1" :
                    (format & Format.H2) != 0 ? "NoteHeadingSize2" : (format & Format.H3) != 0 ? "NoteHeadingSize3" : null;
                if (headingSize is not null) run.SetResourceReference(TextElement.FontSizeProperty, headingSize);
                paragraph.Inlines.Add(run);
                begin = stop;
            }
        }
    }

    internal void SelectSource(int start, int length)
    {
        var begin = SourcePosition(start);
        var end = length == 0 ? begin : SourcePosition(start + length);
        Selection.Select(begin, end);
    }

    internal void WrapAround(IReadOnlyList<Rect> objects, bool page = false)
    {
        if (map is null) return;
        var selection = SourceSelection;
        projecting = true;
        try
        {
            if (!SpatialTextFlow.Apply(this, objects, page)) return;
            var wrapped = SourceMap.Capture(Document);
            if (wrapped.Text != map.Text)
                throw new InvalidOperationException("Wrapping a note changed its source text.");
            map = wrapped;
            SelectSource(selection.Start, selection.Length);
#if MERCURY_FULL
            InvalidateConceptAdorner();
#endif
        }
        finally { projecting = false; }
    }

    internal TextPointer SourcePosition(int index) =>
        map?.Position(index - CountBefore(extraReturns, index)) ?? Document.ContentStart;

    internal int SourceOffset(TextPointer? point)
    {
        if (point is null || map is null) return Markdown.Length;
        // SelectionChanged can observe a live pointer just before TextChanged updates the map.
        return OriginalOffset(Math.Clamp(map.Offset(point), 0, map.Text.Length));
    }

    internal SourceSpan? EmbeddedSpan(FrameworkElement card)
    {
        if (map?.Embedded(card) is not { } part) return null;
        return new SourceSpan(OriginalOffset(part.Start), OriginalOffset(part.End) - 1);
    }

    protected override void OnTextChanged(TextChangedEventArgs e)
    {
        base.OnTextChanged(e);
        if (projecting || map is null || e.Changes.Count == 0) return;
        var before = map.Text;
        map = SourceMap.Capture(Document);
        if (map.Text == before) return;
        SpatialTextFlow.Invalidate(Document);
        var edit = SourceEdit.Between(before, map.Text);
        var first = OriginalOffset(edit.Start);
        var last = OriginalOffset(edit.Start + edit.Removed.Length);
        var newline = PreferredNewline(Markdown);
        var inserted = edit.Inserted.Replace("\n", newline, StringComparison.Ordinal);
        var originalEdit = new SourceEdit(first, Markdown[first..last], inserted);
        Markdown = string.Concat(Markdown.AsSpan(0, first), inserted, Markdown.AsSpan(last));
        extraReturns = CarriageReturns(Markdown);
#if MERCURY_FULL
        ShowConceptMarks([]);
#endif
        MarkdownChanged?.Invoke(originalEdit);
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == FontSizeProperty && map is not null)
            MarkdownPreview.ApplyTextSize(Document, FontSize);
    }

    private int OriginalOffset(int offset)
    {
        var low = 0;
        var high = extraReturns.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (extraReturns[middle] - middle < offset) low = middle + 1;
            else high = middle;
        }
        return offset + low;
    }

    private static int CountBefore(int[] positions, int position)
    {
        var index = Array.BinarySearch(positions, position);
        return index >= 0 ? index : ~index;
    }

    private static int[] CarriageReturns(string source)
    {
        var result = new List<int>();
        for (var index = source.IndexOf('\r'); index >= 0 && index < source.Length - 1; index = source.IndexOf('\r', index + 1))
            if (source[index + 1] == '\n') result.Add(index);
        return [.. result];
    }

    private static string PreferredNewline(string source)
    {
        var index = source.AsSpan().IndexOfAny('\n', '\r');
        if (index < 0 || source[index] == '\n') return "\n";
        return index + 1 < source.Length && source[index + 1] == '\n' ? "\r\n" : "\r";
    }

    private static string NormalizeLines(string source) => source.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private sealed class SourceMap(string text, List<SourceMap.Part> parts, TextPointer start, TextPointer end)
    {
        internal sealed record Part(int Start, int Length, TextPointer From, TextPointer To, bool IsText, FrameworkElement? Child)
        {
            internal int End => Start + Length;
        }

        internal string Text { get; } = text;
        internal Part? Embedded(FrameworkElement card) => parts.Find(part => ReferenceEquals(part.Child, card));

        internal int Offset(TextPointer point)
        {
            var low = 0;
            var high = parts.Count;
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (parts[middle].To.CompareTo(point) < 0) low = middle + 1;
                else high = middle;
            }
            if (low == parts.Count) return Text.Length;
            var part = parts[low];
            if (point.CompareTo(part.From) <= 0) return part.Start;
            return part.IsText ? part.Start + part.From.GetOffsetToPosition(point) : part.End;
        }

        internal TextPointer Position(int offset)
        {
            if (parts.Count == 0) return start.GetInsertionPosition(LogicalDirection.Forward);
            if (offset >= Text.Length) return end.GetInsertionPosition(LogicalDirection.Backward);
            var low = 0;
            var high = parts.Count - 1;
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (parts[middle].End <= offset) low = middle + 1;
                else high = middle;
            }
            var part = parts[low];
            if (offset <= part.Start) return part.From;
            return part.IsText ? part.From.GetPositionAtOffset(offset - part.Start, LogicalDirection.Forward)! : part.To;
        }

        internal static SourceMap Capture(FlowDocument document)
        {
            var parts = new List<Part>();
            var buffer = new StringBuilder();
            var start = document.ContentStart;
            var end = document.ContentEnd;
            Paragraph? previous = null;
            for (var cursor = start; cursor is not null && cursor.CompareTo(end) < 0;)
            {
                var next = cursor.GetNextContextPosition(LogicalDirection.Forward);
                var context = cursor.GetPointerContext(LogicalDirection.Forward);
                if (context == TextPointerContext.Text && next is not null)
                    Add(cursor.GetTextInRun(LogicalDirection.Forward), cursor, next, isText: true);
                else if (context == TextPointerContext.ElementStart)
                {
                    switch (cursor.GetAdjacentElement(LogicalDirection.Forward))
                    {
                        case Floater floater when SpatialTextFlow.IsLayoutOnly(floater):
                            next = floater.ElementEnd;
                            break;
                        case Paragraph line:
                            if (previous is not null) Add("\n", previous.ContentEnd, line.ContentStart);
                            previous = line;
                            break;
                        case LineBreak line:
                            Add("\n", line.ElementStart, line.ElementEnd);
                            next = line.ElementEnd;
                            break;
                        case Inline embedded when embedded.GetValue(MarkupProperty) is VisualNoteEditor.Embedded content:
                            Add(NormalizeLines(content.Markdown), embedded.ElementStart, embedded.ElementEnd, card: content.Card);
                            next = embedded.ElementEnd;
                            break;
                    }
                }
                cursor = next;
            }
            return new SourceMap(buffer.ToString(), parts, start, end);

            void Add(string value, TextPointer from, TextPointer to, bool isText = false, FrameworkElement? card = null)
            {
                parts.Add(new Part(buffer.Length, value.Length, from, to, isText, card));
                buffer.Append(value);
            }
        }
    }
}

internal readonly record struct SourceEdit(int Start, string Removed, string Inserted)
{
    internal static SourceEdit Between(string before, string after) => SpatialGeometry.DiffText(before, after);
}
