using System.IO;
using System.Windows;
using System.Windows.Controls;
using Foldwell.Storage;
using Foldwell.Views;
using Microsoft.Win32;

namespace Foldwell;

public partial class MainWindow
{
    private string? TextPrompt(string title, string label, string? value = null, bool allowEmpty = false, string? description = null)
    {
        var dialog = new LocalDialog(this, title, description);
        var input = new TextBox { Text = value ?? "", MaxLength = 400 };
        dialog.Add(input, label);
        dialog.Buttons("Save", () => allowEmpty || !string.IsNullOrWhiteSpace(input.Text));
        dialog.FocusOn(input);
        return dialog.ShowDialog() == true ? input.Text.Trim() : null;
    }

    private Choice<T>? Choose<T>(string title, string label, Choice<T>[] choices, string? description = null)
    {
        if (choices.Length == 0)
        {
            Status($"There are no items available for “{title}”.");
            return null;
        }
        var dialog = new LocalDialog(this, title, description);
        var picker = new ComboBox
        {
            ItemsSource = choices, DisplayMemberPath = "Label", SelectedIndex = 0,
            IsTextSearchEnabled = true, MaxDropDownHeight = 300
        };
        dialog.Add(picker, label);
        dialog.Buttons("Confirm", () => picker.SelectedItem is Choice<T>);
        dialog.FocusOn(picker);
        return dialog.ShowDialog() == true ? picker.SelectedItem as Choice<T> : null;
    }

    private bool CanSwitchOrBackUp()
    {
        if (busy)
            return false;
#if MERCURY_FULL
        if (aiJobs.IsBusy)
        {
            Status("Finish or cancel the local AI job first.");
            return false;
        }
#endif
        return TrySaveNote(showDialog: true);
    }

    private void SwitchWorkspace() => Run(() =>
    {
        if (!CanSwitchOrBackUp())
            return;
        var picker = new OpenFolderDialog { Title = "Select a workspace or empty local folder" };
        if (picker.ShowDialog(this) == true)
            OpenWorkspace(picker.FolderName);
    }, "Open workspace");

    private void OpenWorkspace(string path)
    {
        if (capture is not null) throw new IOException("Stop and save the active recording before switching workspaces.");
        var normalized = Path.TrimEndingDirectorySeparator(LocalFiles.LocalPath(path));
        if (string.Equals(normalized, workspace.Root, StringComparison.OrdinalIgnoreCase))
            return;
        var next = new Workspace(normalized);
        var changed = preferences with { Workspace = next.Root };
        try
        {
            if (!isolated) App.SavePreferences(changed);
        }
        catch { next.Dispose(); throw; }
        ClosePlayer(remember: false);
        CancelWebPreviews();
        workspace.Dispose();
        workspace = next;
#if MERCURY_FULL
        WatchKnowledgeChanges();
#endif
        preferences = changed;
        linkCache.Clear();
        ResetWorkspaceUi();
        ScheduleTrashCleanup();
        Status(workspace.RecoveryMessages.Count == 0 ? $"Opened {Path.GetFileName(workspace.Root)}." : workspace.RecoveryMessages[0]);
    }

    private async void MakeBackup()
    {
        if (!CanSwitchOrBackUp())
            return;
        var picker = new SaveFileDialog
        {
            Title = "Create workspace backup", FileName = $"Mercury backup {DateTime.Now:yyyy-MM-dd HHmm}.zip",
            Filter = "Workspace backup|*.zip", DefaultExt = ".zip", AddExtension = true, OverwritePrompt = false
        };
        if (picker.ShowDialog(this) != true)
            return;
        var path = picker.FileName;
        var result = await DoWork("Creating workspace backup…", () => { workspace.Backup(path); return path; });
        if (result is not null) Status($"Backup saved to {result}");
    }

    private async void RestoreBackup()
    {
        if (!CanSwitchOrBackUp())
            return;
        var archive = new OpenFileDialog { Title = "Open a Mercury backup", Filter = "Workspace backup|*.zip" };
        if (archive.ShowDialog(this) != true)
            return;
        var parent = new OpenFolderDialog { Title = "Choose where to create the restored workspace" };
        if (parent.ShowDialog(this) != true)
            return;
        var result = await DoWork("Restoring into a new workspace…", () => Workspace.RestoreBackup(archive.FileName, parent.FolderName));
        if (result is not null)
            Run(() => { OpenWorkspace(result); Status($"Restored to {result}"); }, "Open restored workspace");
    }

    private async void ExportAllNotes()
    {
        if (busy || !TrySaveNote(showDialog: true))
            return;
        var notes = workspace.Notes.Values.Where(note => note.Info.State != EntryState.Trash).ToArray();
        if (notes.Length == 0)
        {
            Status("There are no notes to export.");
            return;
        }
        await ExportNotes(notes, "Mercury Markdown");
    }

    private async void ExportCurrentNote()
    {
        if (busy || editorNote is null)
            return;
        var draft = editorNote with
        {
            Info = editorNote.Info with { Title = LocalFiles.CleanTitle(TitleBox.Text, "Untitled note"), Spatial = spatialDraft },
            Body = BodyBox.Text
        };
        await ExportNotes([draft], "Mercury note");
    }

    private async Task ExportNotes(NoteFile[] notes, string label)
    {
        var folder = new OpenFolderDialog { Title = "Choose where to export Markdown" };
        if (folder.ShowDialog(this) != true)
            return;
        var result = await DoWork("Exporting Markdown and linked files…", () => Knowledge.Export(workspace, notes, folder.FolderName, label));
        if (result is not null) Status($"Exported Markdown to {result}");
    }

    private async Task<T?> DoWork<T>(string message, Func<T> action) where T : class
    {
        if (busy)
            return null;
        busy = true;
        WorkspaceLayout.IsEnabled = false;
        Status(message);
        try { return await Task.Run(action); }
        catch (Exception ex) when (IsExpected(ex)) { ShowError("Mercury", ex); return null; }
        finally { WorkspaceLayout.IsEnabled = true; busy = false; }
    }
}
