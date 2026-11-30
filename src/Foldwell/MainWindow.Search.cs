using System.Windows;
using Foldwell.Search;
using Foldwell.Storage;

namespace Foldwell;

public partial class MainWindow
{
    internal string SearchWorkspaceRoot => workspace.Root;

#if MERCURY_FULL
    internal WorkspaceReply SaveAssistantNote(string title, string body, Guid? project = null)
    {
        if (busy || !TrySaveNote(showDialog: false))
            return new(false, "Finish the current edit before saving this reply.");
        workspace.CreateNote(title, body, project, null);
        RebuildTree();
        if (LibraryPane.IsVisible) RefreshLibrary();
        return new(true);
    }
#endif

    internal WorkspaceReply ExecuteSearchRequest(WorkspaceRequest request)
    {
        if (busy || !TrySaveNote(showDialog: true))
            return new(false, "Finish the current edit before opening this item.");
        if (SettingsHost.IsVisible || separateSettings is not null) CloseSettings();
#if MERCURY_FULL
        CloseNoteAssistant(returnFocus: false);
#endif
        if (request is { Operation: WorkspaceOperation.Create } create)
        {
            if (create.Kind == SearchKind.Note)
            {
                var note = workspace.CreateNote(create.Title!, "", null, null);
                RebuildTree();
                OpenDocument(new(note.Info.Id, false), focus: true);
            }
            else
            {
                var project = workspace.SaveProject(new Project(Guid.NewGuid(), create.Title!, "", "stone", false));
                NavigateScope(Scope.Project, project.Id);
            }
            return new(true);
        }
        if (request is { Operation: WorkspaceOperation.Open } entry)
        {
            if (entry.Kind == SearchKind.Project && workspace.Projects.ContainsKey(entry.Id) && !workspace.ProjectIsTrashed(entry.Id))
            { NavigateScope(Scope.Project, entry.Id); return new(true); }
            var audio = entry.Kind == SearchKind.Recording;
            var valid = audio ? workspace.Recordings.TryGetValue(entry.Id, out var recording) &&
                recording.State != EntryState.Trash && !workspace.ProjectIsTrashed(recording.ProjectId) :
                workspace.Notes.TryGetValue(entry.Id, out var note) && note.Info.State != EntryState.Trash && !workspace.ProjectIsTrashed(note.Info.ProjectId);
            if (valid) { OpenDocument(new(entry.Id, audio)); return new(true); }
        }
        return new(false, "This item is unavailable in the current workspace.");
    }
}
