using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media.Imaging;
using Foldwell.Storage;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Block = System.Windows.Documents.Block;
using Inline = System.Windows.Documents.Inline;
using MarkdownBlock = Markdig.Syntax.Block;
using MarkdownTable = Markdig.Extensions.Tables.Table;
using Table = System.Windows.Documents.Table;

namespace Foldwell.Views;

internal sealed class MarkdownPreview(Workspace workspace, Action<string> open, Action<int>? toggleTask,
    Action<WikiLink>? openWiki = null, Func<WikiLink, bool>? wikiExists = null,
    Func<NoteMedia, FrameworkElement?>? makeMedia = null, Func<Guid, FrameworkElement?>? makeAudio = null)
{
    internal sealed record Anchor(SourceSpan Span, bool Literal);
    internal static readonly DependencyProperty AnchorProperty = DependencyProperty.RegisterAttached(
        "SourceAnchor", typeof(Anchor), typeof(MarkdownPreview));

    private static readonly (string Key, double Scale)[] HeadingSizes =
    [
        ("NoteHeadingSize1", 1.75), ("NoteHeadingSize2", 1.4375), ("NoteHeadingSize3", 1.1875)
    ];

    public FlowDocument Render(string body, double textSize)
    {
        var document = new FlowDocument
        {
            PagePadding = new Thickness(0, 0, 8, 24), TextAlignment = TextAlignment.Left
        };
        document.SetResourceReference(TextElement.ForegroundProperty, "Ink");
        document.SetResourceReference(TextElement.FontFamilyProperty, "TextFont");
        ApplyTextSize(document, textSize);
        AddBlocks(Knowledge.Parse(body), document.Blocks);
        return document;
    }

    public static void ApplyTextSize(FlowDocument document, double size)
    {
        document.FontSize = size;
        document.LineHeight = size * 1.55;
        foreach (var (key, scale) in HeadingSizes)
            document.Resources[key] = size * scale;
    }

    private void AddBlocks(ContainerBlock source, BlockCollection destination)
    {
        foreach (var item in source)
            if (RenderBlock(item) is { } block)
            {
                block.SetValue(AnchorProperty, new Anchor(item.Span, false));
                destination.Add(block);
            }
    }

    private Block? RenderBlock(MarkdownBlock item)
    {
        switch (item)
        {
            case HeadingBlock heading:
                var h = new Paragraph { FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 18, 0, 8) };
                h.SetResourceReference(TextElement.FontSizeProperty, HeadingSizes[Math.Min(heading.Level, 3) - 1].Key);
                AddInlines(heading.Inline, h.Inlines);
                return h;
            case ParagraphBlock text:
                var p = new Paragraph { Margin = new Thickness(0, 0, 0, 13) };
                AddInlines(text.Inline, p.Inlines);
                return p;
            case ListBlock list:
                var wpfList = new List { MarkerStyle = list.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                    Padding = new Thickness(28, 0, 0, 0), Margin = new Thickness(0, 0, 0, 10) };
                if (list.IsOrdered && int.TryParse(list.OrderedStart, out var start))
                    wpfList.StartIndex = Math.Max(1, start);
                foreach (var row in list.OfType<ListItemBlock>())
                {
                    var li = new ListItem();
                    AddBlocks(row, li.Blocks);
                    wpfList.ListItems.Add(li);
                }
                return wpfList;
            case QuoteBlock quote:
                var section = new Section { BorderThickness = new Thickness(2, 0, 0, 0), Padding = new Thickness(14, 0, 0, 0) };
                section.SetResourceReference(Block.BorderBrushProperty, "Accent");
                AddBlocks(quote, section.Blocks);
                return section;
            case CodeBlock code:
                var pre = new Paragraph(new Run(code.Lines.ToString()))
                    { Padding = new Thickness(12), Margin = new Thickness(0, 0, 0, 14) };
                pre.SetResourceReference(TextElement.FontFamilyProperty, "MonoFont");
                pre.SetResourceReference(TextElement.BackgroundProperty, "Subtle");
                return pre;
            case ThematicBreakBlock:
                var rule = new Paragraph { BorderThickness = new Thickness(0, 0, 0, 1), Margin = new Thickness(0, 3, 0, 16) };
                rule.SetResourceReference(Block.BorderBrushProperty, "Line");
                return rule;
            case MarkdownTable table:
                return RenderTable(table);
            default:
                return null;
        }
    }

    private Table RenderTable(MarkdownTable table)
    {
        var result = new Table { CellSpacing = 0, Margin = new Thickness(0, 4, 0, 16) };
        var group = new TableRowGroup();
        result.RowGroups.Add(group);
        foreach (var row in table.OfType<Markdig.Extensions.Tables.TableRow>())
        {
            var output = new System.Windows.Documents.TableRow();
            group.Rows.Add(output);
            foreach (var cell in row.OfType<Markdig.Extensions.Tables.TableCell>())
            {
                var column = new System.Windows.Documents.TableCell
                {
                    ColumnSpan = Math.Max(1, cell.ColumnSpan), Padding = new Thickness(10, 4, 10, 0),
                    BorderThickness = new Thickness(0, 0, 1, 1)
                };
                column.SetResourceReference(System.Windows.Documents.TableCell.BorderBrushProperty, "Line");
                if (row.IsHeader)
                {
                    column.FontWeight = FontWeights.SemiBold;
                    column.SetResourceReference(TextElement.BackgroundProperty, "Subtle");
                }
                AddBlocks(cell, column.Blocks);
                output.Cells.Add(column);
            }
        }
        return result;
    }

    private void AddInlines(ContainerInline? source, InlineCollection destination)
    {
        if (source is null)
            return;
        foreach (var item in source)
        {
            Inline? inline = item switch
            {
                LiteralInline literal => Literal(literal),
                HtmlEntityInline entity => new Run(entity.Transcoded.ToString()),
                LineBreakInline => new LineBreak(),
                CodeInline code => Code(code.Content),
                TaskList task => Task(task),
                WikiLink wiki => Wiki(wiki),
                LinkInline link => LinkOrAttachment(link),
                AutolinkInline auto => MediaLink(Workspace.IsWebPreviewUrl(auto.Url)
                    ? new NoteMedia(auto.Span, auto.Url, auto.Url, null, false, MediaLayout.ForLink) : null, auto.Url, null, false),
                EmphasisInline emphasis => Emphasis(emphasis),
                _ => null
            };
            if (inline is not null)
                destination.Add(inline);
        }
    }

    private Inline LinkOrAttachment(LinkInline link)
    {
        if (!link.IsImage && Knowledge.LinkId(link.Url, Knowledge.AudioAttachmentKind) is Guid audio && makeAudio?.Invoke(audio) is { } player)
            return WrapMedia(player, MediaFlow.Inline);
        return MediaLink(NoteMedia.FromLink(link), link.Url, link, link.IsImage);
    }

    private static Run Literal(LiteralInline literal)
    {
        var run = new Run(literal.Content.ToString());
        run.SetValue(AnchorProperty, new Anchor(literal.Span, true));
        return run;
    }

    private Inline MediaLink(NoteMedia? media, string? url, LinkInline? source, bool image)
    {
        if (media is not null && media.Layout.Preview && makeMedia?.Invoke(media) is { } card)
            return WrapMedia(card, media.Layout.Flow);
        return image && source is not null ? Image(source) : Link(url, source);
    }

    internal static Inline WrapMedia(FrameworkElement card, MediaFlow flow)
    {
        if (flow == MediaFlow.Inline)
            return new InlineUIContainer(card) { BaselineAlignment = BaselineAlignment.Center };
        var left = flow == MediaFlow.Left;
        var floater = new Floater(new BlockUIContainer(card))
        {
            HorizontalAlignment = left ? HorizontalAlignment.Left : HorizontalAlignment.Right,
            Margin = left ? new Thickness(0, 4, 14, 8) : new Thickness(14, 4, 0, 8),
            Padding = new Thickness(0)
        };
        BindingOperations.SetBinding(floater, Floater.WidthProperty, new Binding(nameof(FrameworkElement.MaxWidth)) { Source = card });
        return floater;
    }

    private static Run Code(string text)
    {
        var run = new Run(text);
        run.SetResourceReference(TextElement.FontFamilyProperty, "MonoFont");
        run.SetResourceReference(TextElement.BackgroundProperty, "Subtle");
        return run;
    }

    private Span Emphasis(EmphasisInline item)
    {
        Span span = item.DelimiterCount == 2 ? new Bold() : new Italic();
        AddInlines(item, span.Inlines);
        return span;
    }

    private Inline Task(TaskList item)
    {
        var checkbox = new CheckBox
        {
            IsChecked = item.Checked, IsEnabled = toggleTask is not null,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0)
        };
        System.Windows.Automation.AutomationProperties.SetName(checkbox, "Toggle checklist item");
        checkbox.Click += (_, _) => toggleTask?.Invoke(item.Span.Start);
        return new InlineUIContainer(checkbox) { BaselineAlignment = BaselineAlignment.Center };
    }

    private Inline Wiki(WikiLink item)
    {
        if (openWiki is null)
            return new Run(item.Label);
        var link = new Hyperlink(new Run(item.Label));
        var exists = wikiExists?.Invoke(item) == true;
        link.SetResourceReference(TextElement.ForegroundProperty, exists ? "Accent" : "Muted");
        link.ToolTip = exists ? $"Open {item.Label}" : $"Find or create {item.Label}";
        link.Click += (_, _) => openWiki(item);
        return link;
    }

    private Inline Link(string? url, ContainerInline? label)
    {
        if (url is null)
            return new Run();
        if (url.StartsWith('#') || !CanOpen(url))
        {
            var plain = new Span();
            if (label is not null) AddInlines(label, plain.Inlines);
            else plain.Inlines.Add(url);
            return plain;
        }
        var link = new Hyperlink();
        link.SetResourceReference(TextElement.ForegroundProperty, "Accent");
        if (label is not null) AddInlines(label, link.Inlines);
        else link.Inlines.Add(url);
        link.Click += (_, _) => open(url);
        return link;
    }

    private static bool CanOpen(string url) =>
        Knowledge.LinkId(url, "note") is not null || Knowledge.LinkId(url, "audio") is not null ||
        Knowledge.LinkId(url, "asset") is not null || Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme is "https" or "http";

    private Inline Image(LinkInline item)
    {
        var alternative = string.Concat(item.OfType<LiteralInline>().Select(part => part.Content.ToString()));
        if (Knowledge.LinkId(item.Url, "asset") is not Guid id)
            return new Run(alternative.Length == 0 ? "Image" : alternative);
        try
        {
            var path = workspace.AttachmentPath(id) ?? throw new FileNotFoundException();
            using var stream = File.OpenRead(path);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 960;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            var image = new Image { Source = bitmap, MaxWidth = 530, MaxHeight = 380, Stretch = System.Windows.Media.Stretch.Uniform };
            System.Windows.Automation.AutomationProperties.SetName(image, alternative);
            return new InlineUIContainer(image);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or FormatException)
        {
            return Link(item.Url, item);
        }
    }
}
