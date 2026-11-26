using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Foldwell.Storage;

internal sealed partial class Workspace
{
    private ILookup<string, Note>? titleLookup;
    private ILookup<string, Note>? pathLookup;
    public int LinkRevision { get; private set; }

    private void InvalidateLinkLookup()
    {
        titleLookup = pathLookup = null;
        LinkRevision++;
    }

    internal string WikiPath(Note note, string? projectName = null)
    {
        var folder = note.FolderId is Guid id ? FolderLabel(id).Replace(" / ", "/") + "/" : "";
        return $"{projectName ?? ProjectLabel(note.ProjectId)}/{folder}{note.Title}";
    }

    internal static string WikiKey(string target)
    {
        var key = string.Join("/", target.Replace('\\', '/').Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        return key.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? key[..^3].ToUpperInvariant() : key.ToUpperInvariant();
    }

    internal Guid? ResolveWiki(Note source, string target)
    {
        if (target.Length == 0)
            return source.Id;
        var key = WikiKey(target);
        if (source.WikiBindings?.TryGetValue(key, out var bound) == true)
            return notes.ContainsKey(bound) ? bound : null;
        var matches = WikiCandidates(source, target);
        return matches.Length == 1 ? matches[0].Id : null;
    }

    internal Note[] WikiCandidates(Note source, string target)
    {
        var key = WikiKey(target);
        var available = notes.Values.Select(file => file.Info)
            .Where(note => note.State != EntryState.Trash && !ProjectIsTrashed(note.ProjectId));
        if (key.Contains('/'))
        {
            pathLookup ??= available.ToLookup(note => WikiKey(WikiPath(note)));
            return pathLookup[key].ToArray();
        }

        titleLookup ??= available.ToLookup(note => WikiKey(note.Title));
        var matches = titleLookup[key].ToArray();
        if (matches.Length < 2)
            return matches;
        var folder = matches.Where(note => note.ProjectId == source.ProjectId && note.FolderId == source.FolderId).ToArray();
        if (folder.Length > 0)
            return folder;
        var project = matches.Where(note => note.ProjectId == source.ProjectId).ToArray();
        return project.Length > 0 ? project : matches;
    }

    internal string WikiMarkup(Note source, Note target)
    {
        var title = target.Title;
        var path = WikiPath(target);
        static bool Safe(string value) => value.IndexOfAny(['[', ']', '|', '#', '\r', '\n']) < 0;
        if (Safe(title) && ResolveWiki(source, title) == target.Id)
            return $"[[{title}]]";
        if (Safe(path) && ResolveWiki(source, path) == target.Id)
            return $"[[{path}|{title}]]";
        return Knowledge.MakeLink(title, $"note:{target.Id:N}");
    }

    internal HashSet<Guid> LinkedNotes(NoteFile file)
    {
        var result = new HashSet<Guid>();
        foreach (var markdown in Knowledge.Chunks(file))
        {
            if (!markdown.Contains("[[", StringComparison.Ordinal) && !markdown.Contains("note:", StringComparison.OrdinalIgnoreCase))
                continue;
            var parsed = Knowledge.Parse(markdown);
            foreach (var link in parsed.Descendants<LinkInline>())
                if (Knowledge.LinkId(link.Url, "note") is Guid id)
                    result.Add(id);
            foreach (var link in parsed.Descendants<WikiLink>())
                if (ResolveWiki(file.Info, link.Target) is Guid id && id != file.Info.Id)
                    result.Add(id);
        }
        return result;
    }

    private static IEnumerable<WikiLink> WikiLinks(NoteFile file) => Knowledge.Chunks(file)
        .Where(markdown => markdown.Contains("[[", StringComparison.Ordinal))
        .SelectMany(markdown => Knowledge.Parse(markdown).Descendants<WikiLink>());

    // A note can become linkable after its source was saved (for example, from a later import).
    // Capture those resolutions while the previous names and locations still exist.
    private void PreserveWikiTargets(Func<Note, bool> affected, Guid? skip = null, bool pathsOnly = false) =>
        PreserveWikiTargets((_, target, _) => affected(target), skip, pathsOnly);

    private void PreserveWikiTargets(Func<Note, Note, string, bool> affected, Guid? skip = null, bool pathsOnly = false)
    {
        var changes = PlanWikiPreservation(affected, skip, pathsOnly);
        foreach (var file in changes)
            RequireUnchangedNote(file.Info.Id, NotePath(file.Info.Id));
        WriteWikiPreservation(changes);
    }

    private List<NoteFile> PlanWikiPreservation(Func<Note, Note, string, bool> affected, Guid? skip = null, bool pathsOnly = false)
    {
        var changes = new List<NoteFile>();
        foreach (var file in notes.Values)
        {
            if (file.Info.Id == skip) continue;
            Dictionary<string, Guid>? bindings = null;
            foreach (var link in WikiLinks(file))
            {
                if (link.Target.Length == 0) continue;
                var key = WikiKey(link.Target);
                if (pathsOnly && !key.Contains('/')) continue;
                if (file.Info.WikiBindings?.ContainsKey(key) == true) continue;
                if (ResolveWiki(file.Info, link.Target) is not Guid id || !affected(file.Info, notes[id].Info, key)) continue;
                bindings ??= file.Info.WikiBindings is null ? new(StringComparer.Ordinal) : new(file.Info.WikiBindings);
                bindings[key] = id;
            }
            if (bindings is not null)
                changes.Add(file with { Info = file.Info with { WikiBindings = bindings } });
        }
        return changes;
    }

    private void WriteWikiPreservation(IEnumerable<NoteFile> changes)
    {
        foreach (var file in changes)
            WriteNote(file, NotePath(file.Info.Id), existing: true);
    }

    private Dictionary<string, Guid>? BindWikiLinks(NoteFile file)
    {
        Dictionary<string, Guid>? bindings = null;
        foreach (var link in WikiLinks(file))
        {
            if (link.Target.Length == 0)
                continue;
            var key = WikiKey(link.Target);
            if (file.Info.WikiBindings?.TryGetValue(key, out var existing) == true)
                (bindings ??= new(StringComparer.Ordinal))[key] = existing;
            else if (ResolveWiki(file.Info, link.Target) is Guid id)
                (bindings ??= new(StringComparer.Ordinal))[key] = id;
        }
        return bindings;
    }
}
