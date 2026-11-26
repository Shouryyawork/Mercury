using System.Globalization;
using System.Text;
using System.Windows;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Foldwell.Storage;

internal enum MediaFlow { Inline, Left, Right }

internal readonly record struct ImageCrop(int Left, int Top, int Right, int Bottom)
{
    internal const int Units = 10_000;
    internal static ImageCrop Full => new(0, 0, Units, Units);
    internal bool Valid => Left >= 0 && Top >= 0 && Right <= Units && Bottom <= Units && Left < Right && Top < Bottom;

    internal Int32Rect Pixels(int width, int height)
    {
        var left = Math.Min(width - 1, (int)Math.Round((double)Left * width / Units));
        var top = Math.Min(height - 1, (int)Math.Round((double)Top * height / Units));
        var right = Math.Clamp((int)Math.Round((double)Right * width / Units), left + 1, width);
        var bottom = Math.Clamp((int)Math.Round((double)Bottom * height / Units), top + 1, height);
        return new(left, top, right - left, bottom - top);
    }

    internal static ImageCrop? Parse(string text)
    {
        var fields = text.Split(',');
        if (fields.Length != 4 ||
            !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var left) ||
            !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var top) ||
            !int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var right) ||
            !int.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var bottom))
            return null;
        var crop = new ImageCrop(left, top, right, bottom);
        return crop.Valid ? crop : null;
    }
}

internal readonly record struct MediaLayout(bool Preview, int Width, MediaFlow Flow, string Border, ImageCrop? Crop = null, bool Rich = false)
{
    internal static MediaLayout ForImage => new(true, 360, MediaFlow.Inline, "rounded");
    internal static MediaLayout ForLink => new(false, 350, MediaFlow.Inline, "none");
}

internal sealed record NoteMedia(SourceSpan Span, string Url, string Label, string? Title, bool Image, MediaLayout Layout)
{
    private const string Prefix = "foldwell-media-v1:";
    private const string CropPrefix = "foldwell-media-v2:";

    internal static NoteMedia? FromLink(LinkInline link)
    {
        var title = link.Title;
        if (link.Url is not { } url || (link.IsImage ? Knowledge.LinkId(url, "asset") is null :
            !Workspace.IsWebPreviewUrl(url) && !(title?.StartsWith(Prefix, StringComparison.Ordinal) == true && IsWebAddress(url))))
            return null;

        var label = string.Concat(link.Descendants<Inline>().Select(inline => inline switch
        {
            LiteralInline literal => literal.Content.ToString(),
            HtmlEntityInline entity => entity.Transcoded.ToString(),
            CodeInline code => code.Content,
            _ => ""
        }));
        var layout = link.IsImage ? MediaLayout.ForImage : MediaLayout.ForLink;
        var hasCrop = link.IsImage && title?.StartsWith(CropPrefix, StringComparison.Ordinal) == true;
        if (hasCrop || title?.StartsWith(Prefix, StringComparison.Ordinal) == true)
        {
            var fields = title![Prefix.Length..].Split(':', hasCrop ? 6 : 5);
            if (fields.Length == (hasCrop ? 6 : 5) && fields[0] is "card" or "link" or "rich" &&
                int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var width) && width is >= 96 and <= 1200 &&
                Enum.TryParse<MediaFlow>(fields[2], out var flow) && Enum.IsDefined(flow) &&
                fields[3] is "none" or "line" or "rounded" or "accent")
            {
                try
                {
                    title = fields[^1].Length == 0 ? null : Encoding.UTF8.GetString(Convert.FromBase64String(fields[^1]));
                    layout = new(link.IsImage || fields[0] != "link", width, flow, fields[3],
                        hasCrop ? ImageCrop.Parse(fields[4]) : null, Rich: !link.IsImage && fields[0] == "rich");
                }
                catch (FormatException) { }
            }
        }
        return new(link.Span, url, label.Length > 0 ? label : url, title, link.IsImage, layout);
    }

    internal static bool IsWebAddress(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 && uri.IsWellFormedOriginalString();

    internal string ToMarkdown(MediaLayout layout)
    {
        var title = Title is null ? "" : Convert.ToBase64String(Encoding.UTF8.GetBytes(Title));
        var crop = Image && layout.Crop is { Valid: true } value && value != ImageCrop.Full
            ? FormattableString.Invariant($"{value.Left},{value.Top},{value.Right},{value.Bottom}:") : "";
        var prefix = crop.Length == 0 ? Prefix : CropPrefix;
        var mode = !layout.Preview ? "link" : layout.Rich && !Image ? "rich" : "card";
        var settings = FormattableString.Invariant($"{prefix}{mode}:{layout.Width}:{layout.Flow}:{layout.Border}:{crop}{title}");
        var destination = Image ? Url : $"<{Url.Replace("&", "&amp;", StringComparison.Ordinal)}>";
        var label = Label.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal).Replace("*", "&#42;", StringComparison.Ordinal)
            .Replace("_", "&#95;", StringComparison.Ordinal).Replace("`", "&#96;", StringComparison.Ordinal);
        return Knowledge.MakeLink(label, $"{destination} \"{settings}\"", Image);
    }
}
