using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Foldwell.Storage;

namespace Foldwell.Search;

internal sealed class SearchCatalog
{
    private readonly Dictionary<string, (long Bytes, DateTime Time, SearchItem? Item)> entries = new(StringComparer.OrdinalIgnoreCase);
    private SearchItem[] apps = [];
    private DateTimeOffset lastApps;
    private string? lastRoot;
    internal static readonly (string Name, string Page, string Alias)[] Settings = WindowsSettingsCatalog.Pages;

    internal SearchItem[] GetApplications()
    {
        if (DateTimeOffset.UtcNow - lastApps > TimeSpan.FromMinutes(5))
        {
            var start = Stopwatch.GetTimestamp();
            try { apps = WindowsCatalog.Applications(); lastApps = DateTimeOffset.UtcNow; }
            catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException)
            { SearchDiagnostics.Log("Warning", "Shell catalog", error.GetType().Name); }
            SearchDiagnostics.Stage("Application discovery", start);
        }
        return apps;
    }

    internal SearchItem[] Build(string root, SearchOptions options, CancellationToken token)
    {
        GetApplications();
        var start = Stopwatch.GetTimestamp();
        token.ThrowIfCancellationRequested();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.Equals(lastRoot, root, StringComparison.OrdinalIgnoreCase)) { entries.Clear(); lastRoot = root; }
        var projects = new HashSet<Guid>();
        var workspace = new List<SearchItem>();
        if (File.Exists(Path.Combine(root, TitaniumPaths.WorkspaceMarker)))
        {
            foreach (var item in WorkspaceItems("projects", "*.json", SearchKind.Project))
            {
                if (item.Action is OpenEntry project) projects.Add(project.Id);
                workspace.Add(item);
            }
            workspace.AddRange(WorkspaceItems("notes", "*.md", SearchKind.Note)
                .Where(item => item.Project is null || projects.Contains(item.Project.Value)));
            workspace.AddRange(WorkspaceItems("recordings", "*.json", SearchKind.Recording)
                .Where(item => item.Project is null || projects.Contains(item.Project.Value)));
        }
        foreach (var old in entries.Keys.Where(path => !seen.Contains(path)).ToArray()) entries.Remove(old);
        var known = KnownPaths().SelectMany(entry => Browse(entry.Path, entry.Name, token))
            .DistinctBy(item => item.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        var settings = Settings.Where(entry => entry.Page.Length != 0).Select(entry => new SearchItem("settings:" + entry.Page, entry.Name, "Windows settings",
            SearchKind.Setting, new OpenSetting(entry.Page), entry.Alias,
            Aliases: entry.Page == "bluetooth" ? ["bt", "bluetooth"] : null));
        SearchDiagnostics.Metrics = SearchDiagnostics.Metrics with
        {
            Apps = apps.Length, Workspace = workspace.Count, LocalFiles = known.Length,
            SourceBytes = entries.Values.Sum(file => file.Bytes), BuildMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds
        };
        SearchItem[] results = [.. SearchServices.Merge(apps, options), .. workspace, .. known, .. settings, .. Tools.BuiltIns];
        SearchDiagnostics.Stage("Local index load and assembly", start);
        return results;

        IEnumerable<SearchItem> WorkspaceItems(string area, string pattern, SearchKind kind)
        {
            var folder = Path.Combine(root, area);
            if (!Directory.Exists(folder)) yield break;
            LocalFiles.RequirePlainPath(folder);
            foreach (var path in Directory.EnumerateFiles(folder, pattern))
            {
                token.ThrowIfCancellationRequested();
                seen.Add(path);
                SearchItem? item;
                try
                {
                    var info = new FileInfo(path);
                    var size = info.Length;
                    var time = info.LastWriteTimeUtc;
                    if (entries.TryGetValue(path, out var cached) && cached.Bytes == size && cached.Time == time)
                        item = cached.Item;
                    else
                    {
                        LocalFiles.RequirePlainPath(path);
                        item = Read(path, size, kind);
                        entries[path] = (size, time, item);
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
                { continue; }

                if (item is not null) yield return item;
            }
        }
    }

    private static SearchItem? Read(string path, long size, SearchKind kind)
    {
        if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id)) return null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        string title, keywords = "", body = "";
        Guid? project;
        if (kind == SearchKind.Note)
        {
            if (reader.ReadLine() != "---" || reader.ReadLine() is not { } header || reader.ReadLine() != "---") return null;
            var note = JsonSerializer.Deserialize<NoteIndexHeader>(header, LocalFiles.CompactJson);
            if (note is null || note.Id != id || note.State == EntryState.Trash || note.Title is null) return null;
            title = note.Title;
            project = note.ProjectId;
            keywords = string.Join(' ', note.Tags ?? []);
            var buffer = new char[(int)Math.Min(24_576, size)];
            body = new string(buffer, 0, reader.ReadBlock(buffer));
        }
        else if (kind == SearchKind.Project)
        {
            var entry = JsonSerializer.Deserialize<Project>(reader.ReadToEnd(), LocalFiles.Json);
            if (entry is null || entry.Id != id || entry.TrashedAt is not null || entry.Name is null) return null;
            title = entry.Name;
            body = entry.Description ?? "";
            project = null;
        }
        else
        {
            var entry = JsonSerializer.Deserialize<Recording>(reader.ReadToEnd(), LocalFiles.Json);
            if (entry is null || entry.Id != id || entry.State == EntryState.Trash || entry.Title is null) return null;
            title = entry.Title;
            project = entry.ProjectId;
        }
        return new($"{kind}:{id:N}", title, $"Mercury {kind.ToString().ToLowerInvariant()}", kind,
            new OpenEntry(kind, id), keywords, body, project);
    }

    private sealed record NoteIndexHeader(Guid Id, string Title, Guid? ProjectId, string[]? Tags, EntryState State);

    internal static (string Name, string Path)[] KnownPaths() =>
    [
        ("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),
        ("Downloads", WindowsCatalog.Downloads()),
        ("Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
        ("Music folder", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic)),
        ("Pictures", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures))
    ];

    private static IEnumerable<SearchItem> Browse(string path, string title, CancellationToken token)
    {
        if (path.Length == 0 || !Directory.Exists(path)) yield break;
        yield return WindowsCatalog.FileItem(path, true, title);
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
        string[] children;
        try { children = Directory.EnumerateFileSystemEntries(path, "*", options).Take(512).ToArray(); }
        catch (IOException) { yield break; }
        catch (UnauthorizedAccessException) { yield break; }
        foreach (var child in children)
        {
            token.ThrowIfCancellationRequested();
            yield return WindowsCatalog.FileItem(child, Directory.Exists(child));
        }
    }
}
