using System.IO;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Parsers.Inlines;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Foldwell.Storage;

internal static partial class Knowledge
{
    internal const string AudioAttachmentKind = "foldwell:audio";
    internal const string AudioTranscriptKind = "foldwell:audio:transcript";
    internal static readonly MarkdownPipeline Pipeline = CreatePipeline();

    private static MarkdownPipeline CreatePipeline()
    {
        var builder = new MarkdownPipelineBuilder().UsePipeTables().UseTaskLists().UseAutoLinks().UsePreciseSourceLocation().DisableHtml();
        builder.InlineParsers.InsertBefore<LinkInlineParser>(new WikiLinkParser());
        return builder.Build();
    }

    internal static MarkdownDocument Parse(string body) => Markdown.Parse(body, Pipeline);
    internal static string PlainText(string body) => Markdown.ToPlainText(body, Pipeline);
    internal static IEnumerable<LinkInline> Links(string body) => Parse(body).Descendants<LinkInline>();

    internal static IEnumerable<string> Chunks(NoteFile file)
    {
        yield return file.Body;
        if (file.Info.Spatial is not { } layout) yield break;
        foreach (var item in layout.Items)
            if (item.Kind != SpatialKind.Body && !string.IsNullOrWhiteSpace(item.Markdown))
                yield return item.Markdown;
    }

    internal static IEnumerable<LinkInline> Links(NoteFile file) => Chunks(file).SelectMany(Links);

    internal static string DocumentText(NoteFile file) =>
        file.Info.Spatial is null ? file.Body : string.Join("\n\n", Chunks(file));

    internal static string PlainText(NoteFile file) => string.Join("\n\n", Chunks(file).Select(PlainText));

    internal static Guid? LinkId(string? url, string kind)
    {
        if (kind == "audio" && url?.StartsWith(AudioAttachmentKind + ":", StringComparison.OrdinalIgnoreCase) == true)
            return LinkId(url, AudioAttachmentKind) ?? LinkId(url, AudioTranscriptKind);
        if (url is null || !url.StartsWith(kind + ":", StringComparison.OrdinalIgnoreCase)) return null;
        var value = url.AsSpan(kind.Length + 1);
        var hash = value.IndexOf('#');
        if (kind == "note" && hash >= 0) value = value[..hash];
        return Guid.TryParse(value, out var id) ? id : null;
    }

    internal static string HeadingSlug(string heading) =>
        SpacePattern().Replace(HeadingPunctuation().Replace(heading.Trim().ToLowerInvariant(), ""), "-");

    internal static HashSet<Guid> NoteLinks(string body) => Links(body)
        .Select(link => LinkId(link.Url, "note")).OfType<Guid>().ToHashSet();

    internal static string MakeLink(string title, string url, bool image = false) =>
        $"{(image ? "!" : "")}[{title.Replace("\\", "\\\\").Replace("[", "\\[").Replace("]", "\\]")}]({url})";

    internal static string AudioAttachment(Recording recording) =>
        MakeLink(recording.Title, $"{AudioAttachmentKind}:{recording.Id:N}");

    internal static bool HasAudioReference(string body, Guid recordingId, string kind) =>
        body.Contains(kind + ":", StringComparison.OrdinalIgnoreCase) &&
        Links(body).Any(link => !link.IsImage && LinkId(link.Url, kind) == recordingId);

    internal static bool HasAudioReference(NoteFile note, Guid recordingId, string kind) =>
        Chunks(note).Any(body => HasAudioReference(body, recordingId, kind));

    internal static string AppendAudioBlock(string body, string block, Guid recordingId, string kind)
    {
        if (body.Length == 0) return block;
        var appended = body + "\n\n" + block;
        // An unfinished Markdown code fence can hide a link appended at the end.
        return HasAudioReference(appended, recordingId, kind) ? appended : block + "\n\n" + body;
    }

    internal static string[] Tags(string input) => input.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Select(tag => tag.TrimStart('#').Trim()).Where(tag => tag.Length > 0)
        .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();

    internal static bool Matches(string query, params string?[] fields) =>
        query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .All(term => fields.Any(field => field?.Contains(term, StringComparison.OrdinalIgnoreCase) == true));

    internal static string Excerpt(string body)
    {
        var content = body[..Math.Min(body.Length, 900)];
        content = LinkTextPattern().Replace(content, "$1");
        content = SpacePattern().Replace(content, " ").Trim(' ', '#', '-', '*', '`');
        if (content.Length > 195)
            content = content[..195].TrimEnd() + "…";
        return content;
    }

    internal static string RewriteUrls(string body, Func<string, string?> resolve)
    {
        var edits = new Dictionary<(int Start, int Length), string>();
        foreach (var link in Links(body))
        {
            if (link.Url is not { } url || resolve(url) is not { } replacement || link.IsAutoLink)
                continue;
            var span = link.Reference?.UrlSpan ?? link.UrlSpan;
            if (span.Start < 0 || span.End >= body.Length || span.Length < 1)
                continue;
            // A missing span can point at the first character. Verify it before replacing text.
            var literal = body.Substring(span.Start, span.Length);
            if (!string.Equals(literal, url, StringComparison.Ordinal))
                continue;
            edits[(span.Start, span.Length)] = replacement;
        }
        foreach (var (range, value) in edits.OrderByDescending(edit => edit.Key.Start))
            body = body.Remove(range.Start, range.Length).Insert(range.Start, value);
        return body;
    }

    internal static NoteFile[] Import(Workspace workspace, string[] sources, Guid? project, Guid? folder)
    {
        var files = sources.Select(LocalFiles.LocalPath).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(path => path, _ => Guid.NewGuid(), StringComparer.OrdinalIgnoreCase);
        var assets = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var result = new List<NoteFile>();
        foreach (var (path, id) in files)
        {
            var body = File.ReadAllText(path);
            var directory = Path.GetDirectoryName(path)!;
            body = RewriteUrls(body, url =>
            {
                var hash = url.IndexOf('#');
                var relative = Uri.UnescapeDataString(hash < 0 ? url : url[..hash]);
                if (string.IsNullOrWhiteSpace(relative) || relative.StartsWith('#') ||
                    Path.IsPathRooted(relative) || relative.Contains(':') || relative.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                    return null;
                var candidate = Path.GetFullPath(Path.Combine(directory, relative));
                if (files.TryGetValue(candidate, out var noteId))
                    return $"note:{noteId:N}" + (hash >= 0 ? url[hash..] : "");
                if (!LocalFiles.IsWithin(directory, candidate) || !File.Exists(candidate))
                    return null;
                if (!assets.TryGetValue(candidate, out var asset))
                    assets[candidate] = asset = workspace.Attach(candidate).Id;
                return $"asset:{asset:N}";
            });
            var now = DateTimeOffset.UtcNow;
            result.Add(workspace.SaveNote(new NoteFile(new Note(id, Path.GetFileNameWithoutExtension(path), project, folder,
                [], false, false, EntryState.Active, null, now, now), body)));
        }
        return result.ToArray();
    }

    internal static string Export(Workspace workspace, IEnumerable<NoteFile> files, string parent, string label)
    {
        parent = LocalFiles.LocalPath(parent);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var directory = Path.Combine(parent, $"{LocalFiles.FileName(label)} {DateTime.Now:yyyyMMdd-HHmmss}-{suffix}");
        Directory.CreateDirectory(directory);
        var notes = files.ToDictionary(file => file.Info.Id);
        var names = notes.Values.ToDictionary(file => file.Info.Id,
            file => $"{LocalFiles.FileName(file.Info.Title)}-{file.Info.Id:N}.md");
        var copied = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? ResolveUrl(string url)
        {
            if (LinkId(url, "note") is Guid note && names.TryGetValue(note, out var name))
                return Uri.EscapeDataString(name) + (url.IndexOf('#') is var hash && hash >= 0 ? url[hash..] : "");
            var path = LinkId(url, "asset") is Guid asset ? workspace.AttachmentPath(asset) :
                LinkId(url, "audio") is Guid audio ? workspace.AudioPath(audio) : null;
            if (path is null || !File.Exists(path))
                return null;
            if (!copied.TryGetValue(path, out var relative))
            {
                var media = Directory.CreateDirectory(Path.Combine(directory, "files")).FullName;
                var fileName = $"{Guid.NewGuid():N}-{Path.GetFileName(path)}";
                Workspace.ExportFile(path, Path.Combine(media, fileName));
                copied[path] = relative = "files/" + Uri.EscapeDataString(fileName);
            }
            return relative;
        }

        string RewriteChunk(NoteFile file, string markdown)
        {
            foreach (var link in Parse(markdown).Descendants<WikiLink>().OrderByDescending(link => link.Span.Start))
                if (workspace.ResolveWiki(file.Info, link.Target) is Guid id && names.TryGetValue(id, out var target))
                {
                    var url = Uri.EscapeDataString(target);
                    if (!string.IsNullOrWhiteSpace(link.Heading))
                        url += "#" + Uri.EscapeDataString(HeadingSlug(link.Heading.Split('#').Last()));
                    markdown = markdown.Remove(link.Span.Start, link.Span.Length)
                        .Insert(link.Span.Start, MakeLink(link.Label, url));
                }
            return RewriteUrls(markdown, ResolveUrl);
        }

        foreach (var file in notes.Values)
        {
            var chunks = Chunks(file).Select(chunk => RewriteChunk(file, chunk)).ToArray();
            var body = chunks[0];
            if (chunks.Length > 1)
            {
                var sections = chunks.Where(chunk => !string.IsNullOrWhiteSpace(chunk)).ToArray();
                for (var index = 0; index < sections.Length - 1; index++)
                    if (Parse(sections[index]).LastOrDefault() is FencedCodeBlock { ClosingFencedCharCount: 0 } fence)
                        sections[index] += "\n" + new string(fence.FencedChar, fence.OpeningFencedCharCount);
                body = string.Join("\n\n---\n\n", sections);
            }
            if (file.Info.Plan is { Strokes.Length: > 0 } plan)
            {
                var media = Directory.CreateDirectory(Path.Combine(directory, "files")).FullName;
                var name = $"{file.Info.Id:N}-drawing.svg";
                Foldwell.Views.PlanInk.ExportSvg(plan, Path.Combine(media, name));
                if (Parse(body).LastOrDefault() is FencedCodeBlock { ClosingFencedCharCount: 0 } fence)
                    body += "\n" + new string(fence.FencedChar, fence.OpeningFencedCharCount);
                body += $"\n\n![Plan drawing](files/{name})\n";
            }
            LocalFiles.WriteText(Path.Combine(directory, names[file.Info.Id]), body, replace: false);
        }
        return directory;
    }

    [GeneratedRegex(@"!?\[([^\]]+)\]\([^)]*\)")]
    private static partial Regex LinkTextPattern();
    [GeneratedRegex(@"\s+")]
    private static partial Regex SpacePattern();
    [GeneratedRegex(@"[^\p{L}\p{M}\p{N}\s_-]")]
    private static partial Regex HeadingPunctuation();
}
