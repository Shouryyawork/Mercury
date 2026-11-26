using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Foldwell.Storage;

namespace Foldwell.Checks;

internal static partial class Program
{
    private static void TrashChecks(string temp)
    {
        ProjectTrashChecks(temp);
        TrashRetentionChecks(temp);
    }

    private static void ProjectTrashChecks(string temp)
    {
        var root = Path.Combine(temp, "project-trash");
        Guid projectId, targetId, sourceId, recordingId;
        byte[] audio;
        const string oldPath = "Fieldwork/Interviews/Week one/Field notes";
        using (var workspace = new Workspace(root))
        {
            var project = workspace.SaveProject(new Project(Guid.NewGuid(), "Fieldwork", "Research", "sage", true, Favorite: true));
            projectId = project.Id;
            var parent = workspace.SaveFolder(new Folder(Guid.NewGuid(), projectId, null, "Interviews"));
            var child = workspace.SaveFolder(new Folder(Guid.NewGuid(), projectId, parent.Id, "Week one"));
            var source = workspace.CreateNote("Source", $"[[{oldPath}]]", null, null);
            sourceId = source.Info.Id;
            var target = workspace.CreateNote("Field notes", "Keep the original Markdown.", projectId, child.Id);
            targetId = target.Info.Id;
            target = workspace.SaveNote(target with { Info = target.Info with { State = EntryState.Archived, Favorite = true, Pinned = true } });
            var pending = workspace.BeginCapture("Field recording", projectId, targetId);
            using (var wave = workspace.OpenCapturePart(pending))
                wave.Append([1, 0, 2, 0], 4);

            Throws<InvalidOperationException>(() => workspace.PurgeProject(projectId), "Permanent project deletion requires Trash");
            var trashed = workspace.TrashProject(projectId);
            Check(trashed.TrashedAt.HasValue && workspace.TrashProject(projectId).TrashedAt == trashed.TrashedAt &&
                  workspace.ProjectIsTrashed(projectId) && workspace.ProjectIsArchived(projectId), "Project Trash preserves its prior Archive state and date");
            Check(workspace.WikiCandidates(source.Info, oldPath).Length == 0 &&
                  workspace.ResolveWiki(workspace.Notes[sourceId].Info, oldPath) == targetId, "Project Trash hides new wiki matches and keeps the existing link identity");
            Throws<InvalidOperationException>(() => workspace.PurgeProject(projectId), "Permanent project deletion refuses a pending capture");
            var sameTitleSource = workspace.CreateNote("Outside source", "[[Field notes]]", null, null);
            var otherProject = workspace.SaveProject(new Project(Guid.NewGuid(), "Other", "", "sage", false));
            var sameTitle = workspace.CreateNote("Field notes", "", otherProject.Id, null);
            var restored = workspace.RestoreProject(projectId);
            Check(!workspace.ProjectIsTrashed(projectId) && restored.Archived && restored.Favorite &&
                  workspace.Notes[targetId].Info.FolderId == child.Id, "Project restore preserves Archive, Favorites and its folder tree");
            Check(workspace.ResolveWiki(workspace.Notes[sameTitleSource.Info.Id].Info, "Field notes") == sameTitle.Info.Id,
                "Project restore preserves an outside link when a returning note shares its title");
            var recording = workspace.CompleteCapture(pending)!;
            recordingId = recording.Id;
            audio = File.ReadAllBytes(workspace.AudioPath(recordingId));
            workspace.TrashProject(projectId);

            var notePath = workspace.NotePath(targetId);
            var original = File.ReadAllText(notePath);
            File.AppendAllText(notePath, "\nExternal draft.");
            Throws<IOException>(() => workspace.PurgeProject(projectId), "Project deletion refuses an externally edited note");
            Check(workspace.Recordings[recordingId].ProjectId == projectId && workspace.Folders.ContainsKey(child.Id),
                "External-edit preflight leaves all project placements intact");
            File.WriteAllText(notePath, original);

            var metadataPath = Path.Combine(root, "recordings", recordingId.ToString("N") + ".json");
            var metadata = File.ReadAllText(metadataPath);
            File.AppendAllText(metadataPath, " ");
            Throws<IOException>(() => workspace.PurgeProject(projectId), "Project deletion refuses externally edited recording metadata");
            Check(workspace.Notes[targetId].Info.ProjectId == projectId && File.ReadAllBytes(workspace.AudioPath(recordingId)).SequenceEqual(audio),
                "Recording metadata preflight leaves the note and original WAV intact");
            File.WriteAllText(metadataPath, metadata);

            var folderPath = Path.Combine(root, "folders", parent.Id.ToString("N") + ".json");
            using (var locked = new FileStream(folderPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                Throws<IOException>(() => workspace.PurgeProject(projectId), "A locked project folder makes permanent deletion retryable");
            Check(workspace.ProjectIsTrashed(projectId) && workspace.Folders.ContainsKey(parent.Id) && !workspace.Folders.ContainsKey(child.Id) &&
                  workspace.Notes[targetId].Info is { ProjectId: null, FolderId: null }, "A partial project delete leaves valid Inbox placements and a retryable project");
            workspace.PurgeProject(projectId);
            Check(!workspace.Projects.ContainsKey(projectId) && !workspace.Folders.ContainsKey(parent.Id), "Retry removes the project and its remaining folder records");
        }

        using var reopened = new Workspace(root);
        var note = reopened.Notes[targetId];
        var moved = reopened.Recordings[recordingId];
        Check(note.Info is { ProjectId: null, FolderId: null, State: EntryState.Archived, Favorite: true, Pinned: true } &&
              note.Body == "Keep the original Markdown." && reopened.ResolveWiki(reopened.Notes[sourceId].Info, oldPath) == targetId,
            "Reopening after project deletion preserves Markdown, note state, favorite, pin and wiki link");
        Check(moved.ProjectId is null && moved.NoteIds.SequenceEqual([targetId]) && File.ReadAllBytes(reopened.AudioPath(recordingId)).SequenceEqual(audio),
            "Reopening after project deletion preserves original WAV bytes and note association in Inbox");
    }

    private static void TrashRetentionChecks(string temp)
    {
        var root = Path.Combine(temp, "trash-retention");
        var now = new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero);
        Guid expired, recent, legacy, skipped, changed, recordingId;
        using (var workspace = new Workspace(root))
        {
            var draft = workspace.CreateNote("Expiry boundary", "A note", null, null);
            draft = workspace.SaveNote(draft with { Info = draft.Info with { State = EntryState.Archived } });
            var trashed = workspace.SaveNote(draft with { Info = draft.Info with { State = EntryState.Trash } });
            var resaved = workspace.SaveNote(trashed);
            Check(trashed.Info.TrashedAt.HasValue && resaved.Info.TrashedAt == trashed.Info.TrashedAt &&
                  resaved.Info.PreviousState == EntryState.Archived, "Note Trash records its date and keeps the prior state across saves");
            var restored = workspace.SaveNote(trashed with { Info = trashed.Info with { State = EntryState.Archived } });
            Check(restored.Info.TrashedAt is null && restored.Info.PreviousState is null, "Restoring an archived note clears its Trash metadata");
            expired = TrashNote(workspace, restored).Info.Id;
            recent = TrashNote(workspace, workspace.CreateNote("One tick too young", "", null, null)).Info.Id;
            legacy = TrashNote(workspace, workspace.CreateNote("Legacy", "", null, null)).Info.Id;
            skipped = TrashNote(workspace, workspace.CreateNote("Open note", "", null, null)).Info.Id;
            changed = TrashNote(workspace, workspace.CreateNote("Externally edited", "", null, null)).Info.Id;

            var draftRecording = workspace.BeginCapture("Expired WAV", null, null);
            using (var wave = workspace.OpenCapturePart(draftRecording))
                wave.Append([1, 0], 2);
            var recording = workspace.CompleteCapture(draftRecording)!;
            var inTrash = workspace.SaveRecording(recording with { State = EntryState.Trash });
            Check(inTrash.TrashedAt.HasValue && workspace.SaveRecording(inTrash with { State = EntryState.Active }).TrashedAt is null,
                "Recording Trash timestamps the transition and restore clears it");
            recordingId = workspace.SaveRecording(inTrash).Id;

            SetNoteTrashDate(workspace.NotePath(expired), now.AddDays(-30));
            SetNoteTrashDate(workspace.NotePath(recent), now.AddDays(-30).AddTicks(1));
            SetNoteTrashDate(workspace.NotePath(legacy), null);
            SetNoteTrashDate(workspace.NotePath(skipped), now.AddDays(-31));
            SetNoteTrashDate(workspace.NotePath(changed), now.AddDays(-31));
            var metadata = Path.Combine(root, "recordings", recordingId.ToString("N") + ".json");
            var json = JsonNode.Parse(File.ReadAllText(metadata))!.AsObject();
            json["trashedAt"] = JsonValue.Create(now.AddDays(-31));
            File.WriteAllText(metadata, json.ToJsonString());
        }

        using var reopened = new Workspace(root);
        Check(!JsonSerializer.Deserialize<Preferences>("{}", LocalFiles.Json)!.ClearTrashAfter30Days &&
              reopened.SaveNote(reopened.Notes[legacy]).Info.TrashedAt is null, "Older preferences and undated Trash remain opt-out and undated");
        var changedPath = reopened.NotePath(changed);
        var original = File.ReadAllText(changedPath);
        File.AppendAllText(changedPath, "\nExternal edit.");
        var first = reopened.PurgeExpiredTrash(now, skipNote: skipped, skipRecording: recordingId);
        Check(first is { NotesRemoved: 1, RecordingsRemoved: 0, TotalRemoved: 1 } && first.Failures.Count == 1 &&
              !File.Exists(reopened.NotePath(expired)), "Cleanup removes the exact 30-day note and reports the changed file");
        Check(reopened.Notes.ContainsKey(recent) && reopened.Notes.ContainsKey(legacy) && reopened.Notes.ContainsKey(skipped) &&
              File.Exists(reopened.AudioPath(recordingId)) && File.ReadAllText(changedPath).EndsWith("External edit."),
            "Cleanup preserves recent and legacy Trash, skipped open files, and external edits");
        File.WriteAllText(changedPath, original);
        var recordingPath = Path.Combine(root, "recordings", recordingId.ToString("N") + ".json");
        using (var locked = new FileStream(recordingPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var second = reopened.PurgeExpiredTrash(now, skipNote: skipped);
            Check(second is { NotesRemoved: 1, RecordingsRemoved: 0 } && second.Failures.Count == 1 &&
                  File.Exists(reopened.AudioPath(recordingId)), "A locked recording entry keeps the original WAV for retry");
        }
        var retry = reopened.PurgeExpiredTrash(now, skipNote: skipped);
        Check(retry is { NotesRemoved: 0, RecordingsRemoved: 1, TotalRemoved: 1 } && retry.Failures.Count == 0 &&
              !reopened.Recordings.ContainsKey(recordingId) && !File.Exists(reopened.AudioPath(recordingId)),
            "Retry removes the eligible WAV and its metadata");
    }

    private static NoteFile TrashNote(Workspace workspace, NoteFile note) =>
        workspace.SaveNote(note with { Info = note.Info with { State = EntryState.Trash } });

    private static void SetNoteTrashDate(string path, DateTimeOffset? date)
    {
        using var reader = new StringReader(File.ReadAllText(path));
        reader.ReadLine();
        var json = JsonNode.Parse(reader.ReadLine()!)!.AsObject();
        reader.ReadLine();
        if (date.HasValue)
            json["trashedAt"] = JsonValue.Create(date.Value);
        else
            json.Remove("trashedAt");
        File.WriteAllText(path, $"---\n{json.ToJsonString()}\n---\n{reader.ReadToEnd()}");
    }
}
