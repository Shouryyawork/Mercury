using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Foldwell.Storage;
using Foldwell.Views;

namespace Foldwell;

public partial class MainWindow
{
    private DispatcherTimer? trashCleanupTimer;

    private (string Label, Action Action)[] EntryCommands(EntryRow row) =>
        row.Project ? ProjectCommands(row.Id) : row.Audio ? RecordingCommands(row.Id) : NoteCommands(row.Id);

    private (string Label, Action Action)[] ProjectCommands(Guid id, bool includeOpen = true)
    {
        if (!workspace.Projects.TryGetValue(id, out var project)) return [];
        if (workspace.ProjectIsTrashed(id))
            return [("Restore project", () => RestoreProject(id)), ("Delete project…", () => PurgeProject(id))];
        var actions = new List<(string, Action)>();
        if (includeOpen) actions.Add(("Open project", () => NavigateScope(Scope.Project, id)));
        actions.Add((project.Favorite ? "Remove from Favorites" : "Add to Favorites", () => FavoriteProject(id)));
        actions.Add(("Edit project", () => EditProject(workspace.Projects[id])));
        actions.Add((project.Archived ? "Restore from Archive" : "Archive project", () => ArchiveProject(id)));
        actions.Add(("Move to Trash", () => TrashProject(id)));
        return actions.ToArray();
    }

    private (string Label, Action Action)[] NoteCommands(Guid id)
    {
        if (!workspace.Notes.TryGetValue(id, out var file)) return [];
        var actions = new List<(string, Action)> { ("Open note", () => OpenDocument(new Document(id, false))) };
        if (file.Info.State == EntryState.Trash)
        {
            actions.Add(("Restore note", () => RestoreNote(id)));
            actions.Add(("Delete permanently…", () => PurgeNote(id)));
            return actions.ToArray();
        }
        actions.Add((file.Info.Favorite ? "Remove from Favorites" : "Add to Favorites", () => FavoriteNote(id)));
        actions.Add(("Rename note", () => RenameNote(id)));
        if (Ui.Backlinks)
        {
            actions.Add(("Show backlinks", () => ShowBacklinksFor(id)));
            actions.Add(("Add backlink…", () => AddBacklink(id)));
        }
        actions.Add(("Move to Trash", () => TrashNote(id)));
        return actions.ToArray();
    }

    private (string Label, Action Action)[] RecordingCommands(Guid id)
    {
        if (!workspace.Recordings.TryGetValue(id, out var recording)) return [];
        var open = ("Open recording", (Action)(() => OpenDocument(new Document(id, true))));
        return recording.State == EntryState.Trash
            ? [open, ("Restore recording", () => UpdateRecording(recording with { State = EntryState.Active })),
                ("Delete permanently…", () => PurgeAudio(recording))]
            : [open, ("Rename recording", () => RenameAudio(recording)), ("Move to Trash", () => TrashRecording(id))];
    }

    private void RestoreCurrentNoteClick(object sender, RoutedEventArgs e)
    {
        if (editorNote is { } note) RestoreNote(note.Info.Id);
    }

    private void FavoriteNote(Guid id) => Run(() =>
    {
        if (!TrySaveNote(showDialog: true) || !workspace.Notes.TryGetValue(id, out var file) || file.Info.State == EntryState.Trash) return;
        var saved = workspace.SaveNote(file with { Info = file.Info with { Favorite = !file.Info.Favorite } });
        if (editorNote?.Info.Id == id)
        {
            editorNote = saved;
            UpdateEditorMetadata();
        }
        RebuildTree();
        RefreshLibrary();
        Status(saved.Info.Favorite ? "Added to Favorites." : "Removed from Favorites.");
    }, "Update Favorites");

    private void TrashNote(Guid id) => Run(() =>
    {
        if (!TrySaveNote(showDialog: true) || !workspace.Notes.TryGetValue(id, out var file) || file.Info.State == EntryState.Trash) return;
        workspace.SaveNote(file with { Info = file.Info with { State = EntryState.Trash, PreviousState = file.Info.State } });
        RemoveDocument(new Document(id, false));
        Status($"Moved “{file.Info.Title}” to Trash. You can restore it from Trash.");
    }, "Move note to Trash");

    private void RestoreNote(Guid id) => Run(() =>
    {
        if (!workspace.Notes.TryGetValue(id, out var file) || file.Info.State != EntryState.Trash) return;
        var restored = workspace.SaveNote(file with { Info = file.Info with { State = file.Info.PreviousState ?? EntryState.Active, PreviousState = null } });
        if (editorNote?.Info.Id == id) ShowNote(id, focus: false);
        RebuildTree();
        RefreshLibrary();
        if (graphActive) RefreshGraph();
        RefreshNoteLinks();
        Status($"Restored “{restored.Info.Title}”.");
    }, "Restore note");

    private void PurgeNote(Guid id) => Run(() =>
    {
        if (!workspace.Notes.TryGetValue(id, out var file) || file.Info.State != EntryState.Trash) return;
        if (!LocalDialog.Confirm(this, "Delete note", $"Permanently delete “{file.Info.Title}” from Trash?", "Delete")) return;
        workspace.PurgeNote(id);
        linkCache.Remove(id);
        RemoveDocument(new Document(id, false));
        Status("Note permanently deleted.");
    }, "Delete note");

    private void TrashRecording(Guid id) => Run(() =>
    {
        if (!workspace.Recordings.TryGetValue(id, out var recording) || recording.State == EntryState.Trash) return;
        if (player.Id == id) ClosePlayer();
        workspace.SaveRecording(recording with { State = EntryState.Trash });
        RemoveDocument(new Document(id, true));
        Status($"Moved “{recording.Title}” to Trash. You can restore it from Trash.");
    }, "Move recording to Trash");

    private void RemoveDocument(Document entry)
    {
        tabs.Remove(entry);
        if (document == entry) ShowLibrary();
        else
        {
            RebuildTabs();
            RefreshLibrary();
        }
        RebuildTree();
        if (graphActive) RefreshGraph();
        RefreshNoteLinks();
        RefreshNoteComposeTools();
    }

    private void FavoriteProject(Guid id) => Run(() =>
    {
        if (!workspace.Projects.TryGetValue(id, out var project) || workspace.ProjectIsTrashed(id)) return;
        var saved = workspace.SaveProject(project with { Favorite = !project.Favorite });
        RebuildTree();
        RefreshLibrary();
        Status(saved.Favorite ? "Project added to Favorites." : "Project removed from Favorites.");
    }, "Update Favorites");

    private void TrashProject(Guid id) => Run(() =>
    {
        if (!TrySaveNote(showDialog: true)) return;
        var project = workspace.TrashProject(id);
        bool InProject(Document entry) => entry.Audio ? workspace.Recordings.GetValueOrDefault(entry.Id)?.ProjectId == id :
            workspace.Notes.GetValueOrDefault(entry.Id)?.Info.ProjectId == id;
        if (player.Id is Guid playing && workspace.Recordings.GetValueOrDefault(playing)?.ProjectId == id) ClosePlayer();
        tabs.RemoveAll(InProject);
        if (selectedProject == id || document is not null && InProject(document) ||
            graphCenter is Guid center && workspace.Notes.GetValueOrDefault(center)?.Info.ProjectId == id)
            NavigateScope(Scope.All);
        else
        {
            RebuildTree();
            RebuildTabs();
            RefreshLibrary();
            if (graphActive) RefreshGraph();
            RefreshNoteLinks();
            RefreshNoteComposeTools();
        }
        Status($"Moved “{project.Name}” to Trash with its contents.");
    }, "Move project to Trash");

    private void RestoreProject(Guid id) => Run(() =>
    {
        var project = workspace.RestoreProject(id);
        RebuildTree();
        RefreshLibrary();
        if (graphActive) RefreshGraph();
        RefreshNoteComposeTools();
        Status($"Restored “{project.Name}”.");
    }, "Restore project");

    private void PurgeProject(Guid id) => Run(() =>
    {
        if (!workspace.Projects.TryGetValue(id, out var project) ||
            !workspace.ProjectIsTrashed(id) || !TrySaveNote(showDialog: true)) return;
        if (!LocalDialog.Confirm(this, "Delete project", $"Remove “{project.Name}” and its folders? Its notes and recordings will move to Inbox.", "Delete")) return;
        try { workspace.PurgeProject(id); }
        finally
        {
            RebuildTree();
            RefreshLibrary();
            RefreshNoteComposeTools();
        }
        Status("Project removed. Its files are in Inbox.");
    }, "Delete project");

    private void AddTrashSetting(StackPanel body) =>
        SettingToggle(body, "Clear Trash after 30 days",
            "Permanently delete notes and recordings with a Trash date once they’ve spent 30 days there.",
            preferences.ClearTrashAfter30Days, enabled =>
            {
                Remember(preferences with { ClearTrashAfter30Days = enabled });
                ScheduleTrashCleanup();
            });

    private void InitializeTrashCleanup()
    {
        trashCleanupTimer = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromHours(1) };
        trashCleanupTimer.Tick += (_, _) => CleanExpiredTrash();
        Loaded += (_, _) => ScheduleTrashCleanup();
        Closed += (_, _) => trashCleanupTimer.Stop();
    }

    private void ScheduleTrashCleanup()
    {
        if (trashCleanupTimer is null) return;
        if (!preferences.ClearTrashAfter30Days) { trashCleanupTimer.Stop(); return; }
        trashCleanupTimer.Start();
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(CleanExpiredTrash));
    }

    private void CleanExpiredTrash()
    {
        if (!IsLoaded || busy || !preferences.ClearTrashAfter30Days) return;
        var result = workspace.PurgeExpiredTrash(DateTimeOffset.UtcNow, editorNote?.Info.Id,
            player.Id ?? (document is { Audio: true } recording ? recording.Id : null));
        if (result.TotalRemoved > 0)
        {
            tabs.RemoveAll(entry => entry.Audio ? !workspace.Recordings.ContainsKey(entry.Id) : !workspace.Notes.ContainsKey(entry.Id));
            RebuildTabs();
            RefreshLibrary();
            RefreshNoteLinks();
            Status($"Cleared {result.TotalRemoved} expired Trash items.");
        }
        if (result.Failures.Count > 0) Status($"Some Trash items could not be cleared. {result.Failures[0]}", error: true);
    }
}
