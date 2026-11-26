using Markdig.Helpers;
using Markdig.Parsers;
using Markdig.Syntax.Inlines;

namespace Foldwell.Storage;

internal sealed class WikiLink(string target, string label, string? heading) : LeafInline
{
    public string Target { get; } = target;
    public string Label { get; } = label;
    public string? Heading { get; } = heading;
}

internal sealed class WikiLinkParser : InlineParser
{
    public WikiLinkParser() => OpeningCharacters = ['['];

    public override bool Match(InlineProcessor processor, ref StringSlice slice)
    {
        if (slice.PeekChar(1) != '[')
            return false;
        var start = slice.Start;
        var end = start + 2;
        for (; end < slice.End && end - start <= 1024; end++)
        {
            var c = slice.Text[end];
            if (c is '[' or '\r' or '\n')
                return false;
            if (c != ']')
                continue;
            if (slice.Text[end + 1] != ']')
                return false;
            var value = slice.Text[(start + 2)..end];
            var alias = value.IndexOf('|');
            var address = (alias < 0 ? value : value[..alias]).Trim();
            if (address.Length == 0)
                return false;
            var anchor = address.IndexOf('#');
            var target = (anchor < 0 ? address : address[..anchor]).Trim();
            var heading = anchor < 0 ? null : address[(anchor + 1)..].Trim();
            var label = alias < 0 ? address : value[(alias + 1)..].Trim();
            var position = processor.GetSourcePosition(start, out var line, out var column);
            processor.Inline = new WikiLink(target, label.Length == 0 ? address : label, heading)
            {
                Span = new Markdig.Syntax.SourceSpan(position, processor.GetSourcePosition(end + 1)),
                Line = line,
                Column = column
            };
            slice.Start = end + 2;
            return true;
        }
        return false;
    }
}
