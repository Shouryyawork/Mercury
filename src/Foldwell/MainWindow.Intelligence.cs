extern alias MercurySearch;

using System.IO;
using Foldwell.Search;
using Foldwell.Storage;
using AskMercuryWindow = MercurySearch::Foldwell.Views.AskTitaniumWindow;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Foldwell;

public partial class MainWindow
{
    private AskMercuryWindow? desktopAssistant;
    private Guid? assistantProject;
    private FileSystemWatcher? knowledgeWatch;

    private void AskMercuryClick(object sender, RoutedEventArgs e) => OpenDesktopAssistant();

    private void OpenDesktopAssistant()
    {
        if (busy || SettingsHost.IsVisible || separateSettings is not null || !TrySaveNote(showDialog: true)) return;
        var projectId = document is { Audio: false } ? editorNote?.Info.ProjectId : selectedProject;
        var projectName = projectId is Guid project ? workspace.Projects.GetValueOrDefault(project)?.Name : null;
        if (desktopAssistant is not null && assistantProject == projectId)
        {
            desktopAssistant.OpenText(false, null);
            return;
        }
        desktopAssistant?.Close();
        var window = new AskMercuryWindow(workspace.Root, !AiOptions.Fast, citation =>
        {
            var reply = ExecuteSearchRequest(new(WorkspaceOperation.Open, AskMercuryWindow.Kind(citation), citation.Entry));
            return Task.FromResult(reply.Success ? null : reply.Message);
        }, saveNote: (title, body) =>
        {
            var reply = SaveAssistantNote(title, body, projectId);
            return Task.FromResult(reply.Success ? null : reply.Message);
        }, launchApp: LaunchDesktopApplicationAsync, reduceMotion: Ui.ReducedMotion, translucent: useTransparency && !highContrast,
            project: projectId, contextTitle: projectName, darkTheme: UsesDarkAppearance,
            qaScreen: isolated && Environment.GetCommandLineArgs().Contains("--qa-screen"));
        window.Owner = this;
        assistantProject = projectId;
        desktopAssistant = window;
        window.Closed += (_, _) => { if (ReferenceEquals(desktopAssistant, window)) desktopAssistant = null; };
        window.Show();
        window.ActivateAssistant();
    }
    private DispatcherTimer? knowledgeTimer;

    private static async Task<string?> LaunchDesktopApplicationAsync(string name, CancellationToken token)
    {
        var app = await Task.Run(() =>
            MercurySearch::Foldwell.Search.WindowsCatalog.Applications().FirstOrDefault(candidate =>
                string.Equals(candidate.Title, name.Trim('"'), StringComparison.OrdinalIgnoreCase)), token);
        if (app?.Action is not MercurySearch::Foldwell.Search.OpenApplication discovered) return null;
        var path = MercurySearch::Foldwell.Search.WindowsCatalog.ApplicationTarget(discovered.AppId);
        token.ThrowIfCancellationRequested();
        using var launched = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        return $"Windows accepted the request to open {app.Title}.";
    }

    private void WatchKnowledgeChanges()
    {
        StopKnowledgeWatch();
        desktopAssistant?.Close();
        var root = workspace.Root;
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(450) };
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            try
            {
                var status = await Task.Run(() => new KnowledgeStore(root).Status());
                if (ReferenceEquals(knowledgeTimer, timer)) ShowKnowledgePending(status.Pending);
            }
            catch (Exception error) when (IsExpected(error) || error is System.Text.Json.JsonException or FormatException)
            { if (ReferenceEquals(knowledgeTimer, timer)) ShowKnowledgePending(0); }
        };
        knowledgeTimer = timer;
        ShowKnowledgePending(0);
        timer.Start();
        try
        {
            var watch = new FileSystemWatcher(root) { IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size };
            knowledgeWatch = watch;
            watch.Filters.Add("*.md");
            watch.Filters.Add("*.json");
            watch.Created += Changed;
            watch.Changed += Changed;
            watch.Deleted += Changed;
            watch.Renamed += (_, args) => { Changed(watch, args); Schedule(args.OldFullPath); };
            watch.Error += (_, _) => Queue();
            watch.EnableRaisingEvents = true;
        }
        catch (Exception error) when (IsExpected(error) || error is System.ComponentModel.Win32Exception)
        { knowledgeWatch?.Dispose(); knowledgeWatch = null; }

        void Changed(object sender, FileSystemEventArgs args) => Schedule(args.FullPath);
        void Schedule(string path)
        {
            var area = Path.GetFileName(Path.GetDirectoryName(path));
            if (area is "notes" or "projects" or "recordings" or "transcripts" or ".intelligence") Queue();
        }
        void Queue() => _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!ReferenceEquals(knowledgeTimer, timer)) return;
            timer.Stop();
            timer.Start();
        }));
    }

    private void StopKnowledgeWatch()
    {
        knowledgeTimer?.Stop();
        knowledgeTimer = null;
        knowledgeWatch?.Dispose();
        knowledgeWatch = null;
    }

    private void ShowKnowledgePending(int count)
    {
        CompactKnowledgeBadge.Visibility = ExpandedKnowledgeBadge.Visibility = VisibleWhen(count > 0);
        var detail = count > 0 ? $"Settings · {count} intelligence source changes pending" : "Settings";
        CompactSettings.ToolTip = ExpandedSettings.ToolTip = detail;
        AutomationProperties.SetHelpText(CompactSettings, detail);
        AutomationProperties.SetHelpText(ExpandedSettings, detail);
    }

    private void AddKnowledgeSetting(StackPanel body)
    {
        var root = workspace.Root;
        var hint = SettingHint("Checking for changes…");
        AutomationProperties.SetLiveSetting(hint, AutomationLiveSetting.Polite);
        var running = false;
        var actions = new WrapPanel();
        var cancel = SettingButton("Cancel", () => aiJobs.Cancel(AiFeature.KnowledgeDatabase), "Ghost");
        cancel.Visibility = Visibility.Collapsed;
        var update = new Button { Content = "Update Database" };
        actions.Children.Add(update);
        actions.Children.Add(cancel);
        SettingRow(body, "Mercury Memory", "Analyze saved notes, projects and transcripts for Ask Mercury.", actions);
        body.Children.Add(hint);
        hint.Loaded += async (_, _) => await RefreshStatusAsync();
        update.Click += async (_, _) =>
        {
            if (running || !CanRunAi(message => hint.Text = message)) return;
            if (!TrySaveNote(showDialog: true)) return;
            running = true;
            update.IsEnabled = false;
            cancel.Visibility = Visibility.Visible;
            var progress = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
            progress.Tick += ReadProgress;
            progress.Start();
            try
            {
                var request = new IntelligenceRequest(IntelligenceOperation.UpdateDatabase, root, Quiet: !AiOptions.Fast);
                var response = await WithAiWorkerAsync(AiFeature.KnowledgeDatabase, "Updating intelligence database…",
                    (_, token) => IntelligenceChannel.SendAsync(request, token), showError: false, feedback: message => hint.Text = message);
                if (response?.Database is { } status)
                    hint.Text = Format(status) + (response.EmbeddingModel is null ? " · Text retrieval" : " · Semantic retrieval");
            }
            finally
            {
                progress.Stop();
                running = false;
                update.IsEnabled = true;
                cancel.Visibility = Visibility.Collapsed;
            }
        };

        async void ReadProgress(object? sender, EventArgs e)
        {
            try
            {
                var state = await Task.Run(() => new KnowledgeStore(root).Status());
                if (running && hint.IsLoaded) hint.Text = $"Updating · {Format(state)}";
            }
            catch (Exception error) when (IsExpected(error) || error is System.Text.Json.JsonException or FormatException) { }
        }

        async Task RefreshStatusAsync()
        {
            try
            {
                var state = await Task.Run(() => new KnowledgeStore(root).Status());
                if (!running && hint.IsLoaded) hint.Text = Format(state);
            }
            catch (Exception error) when (IsExpected(error) || error is System.Text.Json.JsonException)
            { if (!running && hint.IsLoaded) hint.Text = error.Message; }
        }

        static string Format(KnowledgeStatus state) => state.Pending > 0
            ? $"{state.Pending} source changes pending · {state.Indexed} current sources"
            : $"{state.Indexed} sources indexed · {state.Findings} findings";
    }
}
