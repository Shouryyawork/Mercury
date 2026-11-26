using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Foldwell.AI;
using Foldwell.Search;
using Foldwell.Storage;
using Foldwell.Views;

namespace Foldwell;

public partial class MainWindow
{
    private IInputElement? assistantReturnFocus;
    private readonly Func<OllamaTextProvider>? createTextProvider;

    private void NoteAssistantClick(object sender, RoutedEventArgs e) => OpenNoteAssistant();

    private void OpenNoteAssistant()
    {
        if (busy || closeAfterAi || NoteAssistantHost.IsVisible || SettingsHost.IsVisible || separateSettings is not null)
            return;
        var hasNote = EditorPane.IsVisible && editorNote is { Info.State: not EntryState.Trash };
        var title = hasNote ? LocalFiles.CleanTitle(TitleBox.Text, "Untitled note") : null;
        var markdown = hasNote ? BodyBox.Text : "";
        var selection = hasNote && ReadViewer.Visibility != Visibility.Visible ? EditorSelectionText : "";
        var hasText = !string.IsNullOrWhiteSpace(markdown);
        var pane = new NoteAssistantPane { Width = Math.Min(410, Math.Max(320, ActualWidth - 32)),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Stretch,
            Margin = new Thickness(12) };
        var backdrop = new Grid();
        backdrop.SizeChanged += (_, e) => pane.Width = Math.Min(410, Math.Max(0, e.NewSize.Width - 24));
        var running = false;
        pane.SourceTitle.Text = title ?? "No note open";
        pane.SourceTitle.ToolTip = title;
        pane.UseSelection.Visibility = VisibleWhen(!string.IsNullOrWhiteSpace(selection));
        pane.TaskControls.Visibility = VisibleWhen(hasText);
        pane.Question.MaxLength = NoteAssistant.MaxQuestionLength;
        pane.Feedback.Text = hasText ? "Choose a task for this note."
            : hasNote ? "Add text to this note to use the assistant." : "Open a note to use the assistant.";
        pane.Tasks.ItemsSource = new Choice<NoteAssistantTask>[]
        {
            new(NoteAssistantTask.Summarize, "Summarize"),
            new(NoteAssistantTask.FindActionItems, "Find action items"),
            new(NoteAssistantTask.AnswerQuestion, "Ask a question")
        };
        pane.Tasks.SelectedIndex = 0;

        void Feedback(string message)
        {
            if (ReferenceEquals(NoteAssistantHost.Content, backdrop))
                pane.Feedback.Text = message;
        }

        void UpdateActions()
        {
            var ask = pane.Tasks.SelectedItem is Choice<NoteAssistantTask> { Value: NoteAssistantTask.AnswerQuestion };
            pane.QuestionControls.Visibility = VisibleWhen(ask);
            pane.Tasks.IsEnabled =
                pane.Question.IsEnabled = pane.UseSelection.IsEnabled = !running;
            pane.Generate.IsEnabled = !running && hasText &&
                (!ask || !string.IsNullOrWhiteSpace(pane.Question.Text));
            pane.Cancel.Visibility = VisibleWhen(running);
            pane.Cancel.IsEnabled = running;
            pane.AskWorkspace.IsEnabled = !running;
        }

        Task<IntelligenceReply?> RunAssistant(string message, IntelligenceRequest request) =>
            WithAiWorkerAsync(AiFeature.NoteAssistant, message, (_, token) => RunAssistantRequest(request, token),
                showError: false, feedback: Feedback);

        pane.ClosePane.Click += (_, _) => CloseNoteAssistant();
        pane.AskWorkspace.Click += (_, _) =>
        {
            if (!CanRunAi(Feedback)) return;
            CloseNoteAssistant(returnFocus: false);
            OpenDesktopAssistant();
        };
        pane.Cancel.Click += (_, _) =>
        {
            aiJobs.Cancel(AiFeature.NoteAssistant);
            pane.Cancel.IsEnabled = false;
            Feedback("Cancelling…");
        };
        pane.Tasks.SelectionChanged += (_, _) => UpdateActions();
        pane.Question.TextChanged += (_, _) => UpdateActions();
        pane.Generate.Click += async (_, _) =>
        {
            if (running || title is null ||
                pane.Tasks.SelectedItem is not Choice<NoteAssistantTask> task) return;
            TextGenerationRequest request;
            try
            {
                var source = pane.UseSelection.Visibility == Visibility.Visible && pane.UseSelection.IsChecked == true
                    ? selection : markdown;
                request = NoteAssistant.CreateRequest(IntelligenceService.PrimaryModel, task.Value, title, source, pane.Question.Text, quiet: !AiOptions.Fast);
            }
            catch (ArgumentException ex)
            {
                Feedback(ex.Message);
                return;
            }
            running = true;
            pane.Result.Visibility = Visibility.Collapsed;
            pane.Reply.Clear();
            UpdateActions();
            try
            {
                var result = (await RunAssistant("Generating a local reply…", new(IntelligenceOperation.Generate, Generation: request)))?.Generation;
                if (result is null || !ReferenceEquals(NoteAssistantHost.Content, backdrop)) return;
                pane.Reply.Text = result.Text;
                pane.Result.Visibility = Visibility.Visible;
                Feedback(result.ReachedOutputLimit ? "The model reached its reply limit. Review the partial draft."
                    : "Review the draft against the source before using it.");
                pane.Result.BringIntoView();
            }
            finally
            {
                running = false;
                UpdateActions();
            }
        };
        pane.CopyResult.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(pane.Reply.Text);
                Feedback("Reply copied.");
            }
            catch (Exception ex) when (IsExpected(ex)) { Feedback("Could not copy the reply. Try again."); }
        };

        HideWikiSuggestions();
        CloseOverlay();
        assistantReturnFocus = Keyboard.FocusedElement;
        backdrop.SetResourceReference(Panel.BackgroundProperty, "OverlayScrim");
        backdrop.Children.Add(pane);
        WorkspaceLayout.IsEnabled = DesktopMenu.IsEnabled = PlayerDock.IsEnabled = false;
        NoteAssistantHost.Content = backdrop;
        NoteAssistantHost.Visibility = Visibility.Visible;
        UpdateNavigationButtons();
        UpdateActions();
        if (hasText) pane.Tasks.Focus(); else pane.AskWorkspace.Focus();
        Motion.Reveal(pane, offsetY: 5);
    }

    private async Task<IntelligenceReply> RunAssistantRequest(IntelligenceRequest request, CancellationToken token)
    {
        if (createTextProvider is null) return await IntelligenceChannel.SendAsync(request, token);
        using var provider = createTextProvider();
        return new(Generation: await provider.GenerateAsync(request.Generation!, token));
    }

    private void CloseNoteAssistant(bool returnFocus = true)
    {
        if (!NoteAssistantHost.IsVisible) return;
        aiJobs.Cancel(AiFeature.NoteAssistant);
        NoteAssistantHost.Visibility = Visibility.Collapsed;
        NoteAssistantHost.Content = null;
        WorkspaceLayout.IsEnabled = DesktopMenu.IsEnabled = PlayerDock.IsEnabled = true;
        UpdateNavigationButtons();
        var target = assistantReturnFocus;
        assistantReturnFocus = null;
        if (!returnFocus) return;
        if (target is UIElement { IsVisible: true, IsEnabled: true } element && element.Focus()) return;
        WorkspaceLocationButton.Focus();
    }
}
