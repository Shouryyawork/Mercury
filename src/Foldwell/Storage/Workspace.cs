using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Foldwell.Audio;

namespace Foldwell.Storage;

internal sealed partial class Workspace : IDisposable
{
    internal const string Marker = TitaniumPaths.WorkspaceMarker;
    private readonly FileStream lease;
    private readonly Dictionary<Guid, Project> projects = new();
    private readonly Dictionary<Guid, Folder> folders = new();
    private readonly Dictionary<Guid, NoteFile> notes = new();
    private readonly Dictionary<Guid, byte[]> savedNoteHashes = new();
    private readonly Dictionary<Guid, JsonNode> unavailableCanvases = new();
    private readonly Dictionary<Guid, Recording> recordings = new();
    private readonly Dictionary<string, string> savedObjectText = new(StringComparer.OrdinalIgnoreCase);
    private readonly object captureJournalGate = new();

    public string Root { get; }
    public WorkspaceInfo Info { get; }
    public IReadOnlyDictionary<Guid, Project> Projects => projects;
    public IReadOnlyDictionary<Guid, Folder> Folders => folders;
    public IReadOnlyDictionary<Guid, NoteFile> Notes => notes;
    public IReadOnlyDictionary<Guid, Recording> Recordings => recordings;
    public List<string> RecoveryMessages { get; } = new();

    internal static readonly string[] DataFolders = ["notes", "projects", "folders", "recordings", "attachments", ".pending", "transcripts", "concepts", WebPreviewArea];

    public Workspace(string directory, bool recover = true)
    {
        Root = Path.TrimEndingDirectorySeparator(LocalFiles.LocalPath(directory));
        Directory.CreateDirectory(Root);
        LocalFiles.RequirePlainPath(Root);
        var marker = Path.Combine(Root, Marker);
        var exists = File.Exists(marker);
        if (!exists && Directory.EnumerateFileSystemEntries(Root).Any(path => Path.GetFileName(path) != ".foldwell.lock"))
            throw new IOException("Select an empty folder or an existing Mercury workspace.");
        try
        {
            lease = new FileStream(Path.Combine(Root, ".foldwell.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new IOException("Mercury could not lock this workspace. Close any other window using it and try again.", ex);
        }

        try
        {
            if (File.Exists(marker))
            {
                LocalFiles.RequirePlainPath(marker);
                Info = LocalFiles.Read<WorkspaceInfo>(marker);
                if (Info.Version != 1 || Info.Id == Guid.Empty)
                    throw new InvalidDataException("This workspace uses an unsupported format.");
            }
            else
            {
                Info = new WorkspaceInfo(1, Guid.NewGuid(), DateTimeOffset.UtcNow);
                LocalFiles.Write(marker, Info, replace: false);
            }
            foreach (var name in DataFolders)
            {
                var path = Directory.CreateDirectory(Area(name)).FullName;
                LocalFiles.RequirePlainPath(path);
            }
            LoadObjects("projects", projects, project => project.Id);
            LoadObjects("folders", folders, folder => folder.Id);
            foreach (var path in Directory.EnumerateFiles(Area("notes"), "*.md"))
            {
                LocalFiles.RequirePlainPath(path);
                var text = File.ReadAllText(path);
                var file = ReadNote(text, path, out var unavailableCanvas);
                CheckId(path, file.Info.Id);
                if (file.Info.Tags is null)
                    throw new InvalidDataException($"Invalid tags in {Path.GetFileName(path)}.");
                notes.Add(file.Info.Id, file);
                savedNoteHashes.Add(file.Info.Id, NoteHash(text));
                if (unavailableCanvas is not null)
                {
                    unavailableCanvases.Add(file.Info.Id, unavailableCanvas);
                    RecoveryMessages.Add($"The canvas in “{file.Info.Title}” could not be opened. The document and original canvas data are still saved.");
                }
            }
            LoadObjects("recordings", recordings, recording => recording.Id);
            foreach (var recording in recordings.Values)
                if (recording.SampleRate <= 0 || recording.Frames < 0 || recording.NoteIds is null)
                    throw new InvalidDataException($"Invalid recording metadata for {recording.Id}.");
            if (recover)
                RecoverCaptures();
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private string Area(string name) => Path.Combine(Root, name);
    private string EntryPath(string area, Guid id, string extension = ".json") =>
        Path.Combine(Area(area), id.ToString("N") + extension);
    public string NotePath(Guid id) => EntryPath("notes", id, ".md");
    public string AudioPath(Guid id) => EntryPath("recordings", id, ".wav");
    internal string PendingAudio(Guid id) => EntryPath(".pending", id, ".wav");

    private void LoadObjects<T>(string area, Dictionary<Guid, T> target, Func<T, Guid> id) where T : class
    {
        foreach (var path in Directory.EnumerateFiles(Area(area), "*.json"))
        {
            LocalFiles.RequirePlainPath(path);
            var entry = LocalFiles.Read<T>(path, out var text);
            CheckId(path, id(entry));
            target.Add(id(entry), entry);
            savedObjectText.Add(path, text);
        }
    }

    private void RequireUnchangedObject(string path)
    {
        LocalFiles.RequirePlainPath(Path.GetDirectoryName(path)!);
        if (!File.Exists(path))
            throw new IOException($"Workspace metadata is missing. Reopen the workspace before continuing. {Path.GetFileName(path)}");
        LocalFiles.RequirePlainPath(path);
        if (File.ReadAllText(path) != savedObjectText[path])
            throw new IOException($"Workspace metadata changed outside Mercury. Reopen the workspace before continuing. {Path.GetFileName(path)}");
    }

    private void WriteObject<T>(string path, T value)
    {
        var existing = savedObjectText.ContainsKey(path);
        if (existing) RequireUnchangedObject(path);
        var text = JsonSerializer.Serialize(value, LocalFiles.Json);
        LocalFiles.WriteText(path, text, replace: existing);
        savedObjectText[path] = text;
    }

    private void DeleteObject(string path)
    {
        RequireUnchangedObject(path);
        File.Delete(path);
        savedObjectText.Remove(path);
    }

    private static void CheckId(string path, Guid id)
    {
        if (id == Guid.Empty || !string.Equals(Path.GetFileNameWithoutExtension(path), id.ToString("N"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Invalid identity in {Path.GetFileName(path)}.");
    }

    private static NoteFile ReadNote(string text, string path, out JsonNode? unavailableCanvas)
    {
        unavailableCanvas = null;
        using var reader = new StringReader(text);
        if (reader.ReadLine() != "---" || reader.ReadLine() is not { } json || reader.ReadLine() != "---")
            throw new InvalidDataException($"{Path.GetFileName(path)} is missing its Mercury metadata header.");
        try
        {
            Note info;
            try
            {
                info = JsonSerializer.Deserialize<Note>(json, LocalFiles.CompactJson)
                    ?? throw new JsonException("Empty metadata.");
                info.Spatial?.Validate();
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is JsonException { Path: { } error } && IsCanvasPath(error))
            {
                if (JsonNode.Parse(json) is not JsonObject metadata)
                    throw;
                var fields = metadata.Where(field => field.Key.Equals("spatial", StringComparison.OrdinalIgnoreCase)).ToArray();
                if (fields.Length != 1 || fields[0].Value is not { } canvas)
                    throw;
                metadata.Remove(fields[0].Key);
                info = metadata.Deserialize<Note>(LocalFiles.CompactJson) ?? throw new JsonException("Empty metadata.");
                unavailableCanvas = canvas;
            }
            info.Plan?.Validate();
            return new NoteFile(info, reader.ReadToEnd());
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            throw new InvalidDataException($"Could not read note metadata in {Path.GetFileName(path)}. {ex.Message}", ex);
        }
    }

    private static bool IsCanvasPath(string path) => path.Equals("$.spatial", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("$.spatial.", StringComparison.OrdinalIgnoreCase);

    internal bool HasUnavailableCanvas(Guid id) => unavailableCanvases.ContainsKey(id);

    public NoteFile CreateNote(string? title, string body, Guid? projectId, Guid? folderId)
    {
        var now = DateTimeOffset.UtcNow;
        var file = new NoteFile(new Note(Guid.NewGuid(), LocalFiles.CleanTitle(title, "Untitled note"), projectId, folderId,
            [], false, false, EntryState.Active, null, now, now), body);
        return SaveNote(file);
    }

    public NoteFile DuplicateNote(Guid id) => CopyNote(notes[id], " copy");

    internal NoteFile CreatePlanCopy(Guid id, double width, double height)
    {
        var source = notes[id];
        if (source.Info.State == EntryState.Trash || ProjectIsTrashed(source.Info.ProjectId) || HasUnavailableCanvas(id))
            throw new InvalidOperationException("Restore the note and its layout before making a plan copy.");
        if (source.Info.Plan is not null) return source;
        var layout = source.Info.Spatial ?? SpatialLayout.Create(showCanvas: false);
        var body = layout.Items.Single(item => item.Id == Guid.Empty);
        if (!layout.ShowCanvas)
        {
            var pageBody = body with
            {
                Bounds = new SpatialBounds(0, 0, Math.Min(width, SpatialLayout.MaxItemSize), body.Bounds.Height)
            };
            layout = layout with { Items = layout.Items.Select(item => item.Id == Guid.Empty ? pageBody : item).ToArray() };
        }
        return CopyNote(source with
        {
            Info = source.Info with
            {
                Spatial = layout with { ShowCanvas = false },
                Plan = new PlanDrawing(id, width + 48, height + 48, [], Left: -24, Top: -24)
            }
        }, " · Plan");
    }

    private NoteFile CopyNote(NoteFile source, string suffix)
    {
        var now = DateTimeOffset.UtcNow;
        var title = LocalFiles.CleanTitle(source.Info.Title, "Untitled note");
        if (title.Length > 160 - suffix.Length)
        {
            var cut = 160 - suffix.Length;
            if (char.IsHighSurrogate(title[cut - 1])) cut--;
            title = title[..cut].TrimEnd();
        }
        return SaveNote(source with
        {
            Info = source.Info with
            {
                Id = Guid.NewGuid(), Title = title + suffix,
                Favorite = false, Pinned = false, Created = now, Modified = now,
                State = EntryState.Active, PreviousState = null, TrashedAt = null,
                Spatial = source.Info.Spatial is { } layout ? layout with { Items = [.. layout.Items] } : null
            }
        });
    }

    public NoteFile SaveNote(NoteFile file)
    {
        file.Info.Plan?.Validate();
        if (file.Info.Spatial is { } layout)
        {
            if (HasUnavailableCanvas(file.Info.Id))
                throw new InvalidDataException("This note already contains canvas data that Mercury cannot open.");
            layout.Validate();
        }
        ValidatePlacement(file.Info.ProjectId, file.Info.FolderId);
        var path = NotePath(file.Info.Id);
        var existing = savedNoteHashes.ContainsKey(file.Info.Id);
        if (existing) RequireUnchangedNote(file.Info.Id, path);
        var previous = notes.GetValueOrDefault(file.Info.Id)?.Info;
        var title = LocalFiles.CleanTitle(file.Info.Title, "Untitled note");
        var now = DateTimeOffset.UtcNow;
        var previousState = previous?.State == EntryState.Trash ? previous.PreviousState : previous?.State;
        var bindingSource = previous is null ? file : file with
        {
            Info = file.Info with
            {
                ProjectId = previous.ProjectId, FolderId = previous.FolderId,
                WikiBindings = file.Info.WikiBindings ?? previous.WikiBindings
            }
        };
        var updated = file with
        {
            Info = file.Info with
            {
                Title = title, Modified = now,
                PreviousState = file.Info.State == EntryState.Trash ? previousState ?? file.Info.PreviousState : null,
                TrashedAt = TrashDate(file.Info.State, previous?.State, previous?.TrashedAt, now),
                WikiBindings = BindWikiLinks(bindingSource)
            }
        };
        var changesLookup = previous is null || previous.Title != updated.Info.Title || previous.ProjectId != updated.Info.ProjectId ||
            previous.FolderId != updated.Info.FolderId || previous.State != updated.Info.State;
        if (previous is not null && changesLookup && previous.State != EntryState.Trash)
            PreserveWikiTargets(note => note.Id == previous.Id, previous.Id);
        WriteNote(updated, path, existing);
        if (changesLookup)
            InvalidateLinkLookup();
        return updated;
    }

    private static byte[] NoteHash(string text) => SHA256.HashData(MemoryMarshal.AsBytes(text.AsSpan()));

    private void RequireUnchangedNote(Guid id, string path)
    {
        LocalFiles.RequirePlainPath(Path.GetDirectoryName(path)!);
        if (!File.Exists(path))
            throw new IOException("This note changed outside Mercury. Export your draft before reopening the workspace.");
        LocalFiles.RequirePlainPath(path);
        if (!NoteHash(File.ReadAllText(path)).AsSpan().SequenceEqual(savedNoteHashes[id]))
            throw new IOException("This note changed outside Mercury. Export your draft before reopening the workspace.");
    }

    private void WriteNote(NoteFile file, string path, bool existing)
    {
        if (existing) RequireUnchangedNote(file.Info.Id, path);
        string json;
        if (unavailableCanvases.TryGetValue(file.Info.Id, out var canvas))
        {
            var metadata = JsonSerializer.SerializeToNode(file.Info, LocalFiles.CompactJson)!.AsObject();
            metadata.Add("spatial", canvas.DeepClone());
            json = metadata.ToJsonString(LocalFiles.CompactJson);
        }
        else json = JsonSerializer.Serialize(file.Info, LocalFiles.CompactJson);
        var text = $"---\n{json}\n---\n{file.Body}";
        LocalFiles.WriteText(path, text, replace: existing);
        notes[file.Info.Id] = file;
        savedNoteHashes[file.Info.Id] = NoteHash(text);
    }

    public void PurgeNote(Guid id)
    {
        if (notes[id].Info.State != EntryState.Trash)
            throw new InvalidOperationException("Move the note to Trash before deleting it permanently.");
        var path = NotePath(id);
        RequireUnchangedNote(id, path);
        File.Delete(path);
        notes.Remove(id);
        savedNoteHashes.Remove(id);
        unavailableCanvases.Remove(id);
        InvalidateLinkLookup();
#if MERCURY_FULL
        PurgeConceptSource(new ConceptSource(id, false));
#endif
    }

    public Project SaveProject(Project project)
    {
        lock (captureJournalGate)
        {
            var updated = project with { Name = LocalFiles.CleanTitle(project.Name, "Untitled project"), Description = project.Description.Trim() };
            if (projects.TryGetValue(updated.Id, out var previous))
            {
                RequireUnchangedObject(EntryPath("projects", updated.Id));
                if (previous.TrashedAt is null && updated.TrashedAt is not null)
                    PreserveWikiTargets(note => note.ProjectId == updated.Id);
                else if (previous.TrashedAt is not null && updated.TrashedAt is null)
                {
                    var returningKeys = notes.Values.Select(file => file.Info)
                        .Where(note => note.ProjectId == updated.Id && note.State != EntryState.Trash)
                        .SelectMany(note => new[] { WikiKey(note.Title), WikiKey(WikiPath(note, updated.Name)) })
                        .ToHashSet(StringComparer.Ordinal);
                    if (returningKeys.Count > 0)
                        PreserveWikiTargets((_, _, key) => returningKeys.Contains(key));
                }
                else if (previous.Name != updated.Name)
                    PreserveWikiTargets(note => note.ProjectId == updated.Id, pathsOnly: true);
            }
            WriteObject(EntryPath("projects", updated.Id), updated);
            projects[updated.Id] = updated;
            InvalidateLinkLookup();
            return updated;
        }
    }

    public Folder SaveFolder(Folder folder)
    {
        ValidatePlacement(folder.ProjectId, folder.ParentId);
        var updated = folder with { Name = LocalFiles.CleanTitle(folder.Name, "Untitled folder") };
        if (folders.TryGetValue(updated.Id, out var existing) &&
            (existing.ParentId != updated.ParentId || existing.ProjectId != updated.ProjectId))
            throw new InvalidOperationException("A folder's parent cannot be changed.");
        if (folders.Values.Any(item => item.Id != updated.Id && item.ParentId == updated.ParentId &&
            item.ProjectId == updated.ProjectId && item.Name.Equals(updated.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("A folder with this name already exists here.");
        if (existing is not null && existing.Name != updated.Name)
            PreserveWikiTargets(note => InFolder(note.FolderId, updated.Id), pathsOnly: true);
        WriteObject(EntryPath("folders", updated.Id), updated);
        folders[updated.Id] = updated;
        InvalidateLinkLookup();
        return updated;
    }

    public void DeleteFolder(Guid id)
    {
        if (folders.Values.Any(folder => folder.ParentId == id) || notes.Values.Any(note => note.Info.FolderId == id))
            throw new InvalidOperationException("Move the notes and subfolders before removing this folder. This includes archived and trashed notes.");
        DeleteObject(EntryPath("folders", id));
        folders.Remove(id);
        InvalidateLinkLookup();
    }

    public bool InFolder(Guid? id, Guid ancestor)
    {
        var seen = new HashSet<Guid>();
        while (id is Guid key && seen.Add(key))
        {
            if (key == ancestor)
                return true;
            id = folders.GetValueOrDefault(key)?.ParentId;
        }
        return false;
    }

    public string FolderLabel(Guid id)
    {
        var parts = new Stack<string>();
        var seen = new HashSet<Guid>();
        Guid? current = id;
        while (current is Guid key && seen.Add(key) && folders.TryGetValue(key, out var folder))
        {
            parts.Push(folder.Name);
            current = folder.ParentId;
        }
        return string.Join(" / ", parts);
    }

    public string ProjectLabel(Guid? project) =>
        project is Guid id && projects.TryGetValue(id, out var entry) ? entry.Name : "Inbox";

    public bool ProjectIsArchived(Guid? project) =>
        project is Guid id && projects.TryGetValue(id, out var entry) && entry.Archived;

    private void ValidatePlacement(Guid? projectId, Guid? folderId)
    {
        if (projectId is Guid project && !projects.ContainsKey(project))
            throw new IOException("The selected project is unavailable.");
        if (folderId is Guid folder && (!folders.TryGetValue(folder, out var parent) || parent.ProjectId != projectId))
            throw new IOException("The selected folder is unavailable in this project.");
    }

    public void Dispose() => lease.Dispose();
}
