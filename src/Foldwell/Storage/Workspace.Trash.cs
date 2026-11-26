using System.IO;

namespace Foldwell.Storage;

internal sealed record TrashCleanupResult(int NotesRemoved, int RecordingsRemoved, IReadOnlyList<string> Failures)
{
    public int TotalRemoved => NotesRemoved + RecordingsRemoved;
}

internal sealed partial class Workspace
{
    private static readonly TimeSpan TrashRetention = TimeSpan.FromDays(30);

    private static DateTimeOffset? TrashDate(EntryState state, EntryState? previous,
        DateTimeOffset? previousDate, DateTimeOffset now)
    {
        if (state != EntryState.Trash)
            return null;
        return previous == EntryState.Trash ? previousDate : now;
    }

    public bool ProjectIsTrashed(Guid? project) =>
        project is Guid id && projects.GetValueOrDefault(id)?.TrashedAt is not null;

    public Project TrashProject(Guid id)
    {
        var project = projects[id];
        return project.TrashedAt.HasValue ? project : SaveProject(project with { TrashedAt = DateTimeOffset.UtcNow });
    }

    public Project RestoreProject(Guid id)
    {
        var project = projects[id];
        return project.TrashedAt.HasValue ? SaveProject(project with { TrashedAt = null }) : project;
    }

    public void PurgeProject(Guid id)
    {
        lock (captureJournalGate)
        {
            if (!ProjectIsTrashed(id))
                throw new InvalidOperationException("Move the project to Trash before deleting it permanently.");

            var path = EntryPath("projects", id);
            RequireUnchangedObject(path);
            RequireNoPendingProjectCapture(id);
            var projectNotes = notes.Values.Where(file => file.Info.ProjectId == id).ToArray();
            var projectRecordings = recordings.Values.Where(entry => entry.ProjectId == id).ToArray();
            var projectFolders = ProjectFolderRemovalOrder(id);

            // Moving notes into Inbox can change title and path matches for existing links.
            var incomingKeys = projectNotes.Where(file => file.Info.State != EntryState.Trash)
                .SelectMany(file => new[] { WikiKey(file.Info.Title), WikiKey($"Inbox/{file.Info.Title}") })
                .ToHashSet(StringComparer.Ordinal);
            var preserved = PlanWikiPreservation((source, _, key) => source.ProjectId == id || incomingKeys.Contains(key));
            foreach (var file in projectNotes.Concat(preserved).DistinctBy(file => file.Info.Id))
                RequireUnchangedNote(file.Info.Id, NotePath(file.Info.Id));
            foreach (var entry in projectRecordings)
                RequireUnchangedObject(EntryPath("recordings", entry.Id));
            foreach (var folder in projectFolders)
                RequireUnchangedObject(EntryPath("folders", folder.Id));

            // Every move is valid by itself. If a later write fails, the project stays in
            // Trash and retrying can finish the remaining moves without touching saved media.
            try
            {
                WriteWikiPreservation(preserved);
                foreach (var file in projectNotes)
                {
                    var current = notes[file.Info.Id];
                    var moved = current with { Info = current.Info with { ProjectId = null, FolderId = null } };
                    WriteNote(moved, NotePath(moved.Info.Id), existing: true);
                }
                foreach (var entry in projectRecordings)
                {
                    var moved = entry with { ProjectId = null };
                    WriteObject(EntryPath("recordings", entry.Id), moved);
                    recordings[entry.Id] = moved;
                }
                foreach (var folder in projectFolders)
                {
                    DeleteObject(EntryPath("folders", folder.Id));
                    folders.Remove(folder.Id);
                }
                DeleteObject(path);
                projects.Remove(id);
            }
            finally
            {
                InvalidateLinkLookup();
            }
        }
    }

    private Folder[] ProjectFolderRemovalOrder(Guid project)
    {
        var projectFolders = folders.Values.Where(folder => folder.ProjectId == project).ToArray();
        var ids = projectFolders.Select(folder => folder.Id).ToHashSet();
        if (notes.Values.Any(file => file.Info.ProjectId != project && file.Info.FolderId is Guid folder && ids.Contains(folder)) ||
            folders.Values.Any(folder => folder.ProjectId != project && folder.ParentId is Guid parent && ids.Contains(parent)))
            throw new IOException("A folder in this project is also used outside it. Resolve those placements before deleting the project.");

        var children = projectFolders.Where(folder => folder.ParentId.HasValue).ToLookup(folder => folder.ParentId!.Value);
        var pending = new Queue<Folder>(projectFolders.Where(folder => folder.ParentId is not Guid parent || !ids.Contains(parent)));
        var order = new List<Folder>(projectFolders.Length);
        while (pending.TryDequeue(out var folder))
        {
            order.Add(folder);
            foreach (var child in children[folder.Id])
                pending.Enqueue(child);
        }
        if (order.Count != projectFolders.Length)
            throw new IOException("A folder in this project points back to itself. Resolve the folder hierarchy before deleting the project.");
        order.Reverse();
        return order.ToArray();
    }

    private void RequireNoPendingProjectCapture(Guid project)
    {
        var pending = Area(".pending");
        LocalFiles.RequirePlainPath(pending);
        foreach (var path in Directory.EnumerateFiles(pending, "*.json"))
        {
            LocalFiles.RequirePlainPath(path);
            var draft = LocalFiles.Read<CaptureDraft>(path);
            if (draft.Info is null)
                throw new InvalidDataException("A pending recording is missing its session metadata.");
            CheckId(path, draft.Info.Id);
            if (draft.Info.ProjectId == project)
                throw new InvalidOperationException("Finish or recover the project's pending recording before deleting the project.");
        }
    }

    public TrashCleanupResult PurgeExpiredTrash(DateTimeOffset now, Guid? skipNote = null, Guid? skipRecording = null)
    {
        static bool IsExpired(EntryState state, DateTimeOffset? trashedAt, DateTimeOffset now) =>
            state == EntryState.Trash && trashedAt is DateTimeOffset date && now - date >= TrashRetention;

        var failures = new List<string>();
        var notesRemoved = 0;
        foreach (var file in notes.Values.Where(file =>
                     file.Info.Id != skipNote && IsExpired(file.Info.State, file.Info.TrashedAt, now)).ToArray())
        {
            try
            {
                PurgeNote(file.Info.Id);
                notesRemoved++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failures.Add($"Could not delete note “{file.Info.Title}”. {ex.Message}");
            }
        }

        var recordingsRemoved = 0;
        foreach (var entry in recordings.Values.Where(entry =>
                     entry.Id != skipRecording && IsExpired(entry.State, entry.TrashedAt, now)).ToArray())
        {
            try
            {
                PurgeRecording(entry.Id);
                recordingsRemoved++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failures.Add($"Could not delete recording “{entry.Title}”. {ex.Message}");
            }
        }
        return new TrashCleanupResult(notesRemoved, recordingsRemoved, failures.AsReadOnly());
    }
}
