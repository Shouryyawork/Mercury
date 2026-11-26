using System.Runtime.CompilerServices;
using System.Windows;
using Foldwell.Views;

namespace Foldwell.Search;

internal partial class SearchWindow
{
    private AskTitaniumWindow? assistant;
    private string? assistantRoot;
    private readonly Func<string, string, string, Task<string?>>? saveAssistantNote;

    private void ShowSystemControls()
    {
        Dismiss(immediate: true, restoreFocus: false);
        new SystemControlsWindow().ShowDialog();
    }

    private void AskTitaniumClicked(object sender, RoutedEventArgs e) => OpenAssistant(input: Input.Text);

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void OpenAssistant(bool submit = false, string? input = null)
    {
        var root = intelligenceWorkspace();
        Dismiss(immediate: true, restoreFocus: false);
        if (assistant is not null && string.Equals(root, assistantRoot, StringComparison.OrdinalIgnoreCase))
        {
            assistant.OpenText(submit, input);
            return;
        }
        assistant?.Close();
        var window = new AskTitaniumWindow(root, quiet: true, async citation =>
        {
            if (!string.Equals(root, intelligenceWorkspace(), StringComparison.OrdinalIgnoreCase))
                return "The active workspace changed. Reopen Ask Mercury to see its sources.";
            var reply = await tools.Execute(new OpenEntry(AskTitaniumWindow.Kind(citation), citation.Entry));
            return reply.Success ? null : reply.Message ?? "The source is unavailable.";
        }, input, submit,
            saveAssistantNote is null ? null : (title, body) => saveAssistantNote(root, title, body),
            OpenAssistantApplication, reduceMotion(), profile.Options.Translucent, () => Toggle(), qaScreen);
        assistant = window;
        assistantRoot = root;
        window.Closed += (_, _) => { if (ReferenceEquals(window, assistant)) assistant = null; };
        window.Show();
        window.ActivateAssistant();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void SuspendAssistant() => assistant?.SuspendForSearch();

    private async Task<string?> OpenAssistantApplication(string name, CancellationToken token)
    {
        var normalized = SearchRanker.Normalize(name.Trim('"'));
        if (normalized.Length == 0) return null;
        if (snapshot.Length == 0) await RefreshCatalog(token);
        var item = snapshot.FirstOrDefault(candidate => candidate.Action is OpenApplication &&
            SearchRanker.Normalize(candidate.Title) == normalized);
        if (item is null) return null;
        token.ThrowIfCancellationRequested();
        var result = await tools.Execute(item.Action);
        return result.Message ?? (result.Success ? $"Windows accepted the request to open {item.Title}." : $"{item.Title} could not be opened.");
    }
}
