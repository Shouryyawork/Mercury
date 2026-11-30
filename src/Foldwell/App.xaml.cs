using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using Foldwell.Search;
using Foldwell.Storage;

namespace Foldwell;

internal static class WorkspaceEntryPoint
{
    [STAThread]
    private static void Main(string[] args)
    {
#if MERCURY_FULL
        if (args is [IntelligenceChannel.BrokerArgument]) { Environment.ExitCode = IntelligenceChannel.RunBroker(); return; }
#endif
        new App().Run();
    }
}

public partial class App : Application
{
    internal static string SettingsFolder => TitaniumPaths.SettingsFolder;
    internal static string DefaultWorkspace => TitaniumPaths.DefaultWorkspace;
#if MERCURY_FULL
    internal static string AiFolder { get; private set; } = SettingsFolder;
#endif
    private static string PreferencesPath => TitaniumPaths.PreferencesPath;
    private readonly CancellationTokenSource channel = new();
    private Mutex? instance;
    private MainWindow? workspaceWindow;
    private string? isolatedPath;
    private bool loadedWorkspaceResources;
    private DispatcherTimer? bootstrap;

    internal static void SavePreferences(Preferences preferences)
    {
        Directory.CreateDirectory(SettingsFolder);
        LocalFiles.Write(PreferencesPath, preferences);
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        isolatedPath = TitaniumPaths.IsolatedWorkspace(e.Args);
        var forwarded = e.Args.FirstOrDefault(x => x is "--launcher" or "--search" or "--assistant" ||
            x.StartsWith("titanium-search:", StringComparison.OrdinalIgnoreCase));
        if (forwarded is not null) { Shutdown(LaunchSearch(forwarded) ? 0 : 1); return; }

        var suffix = TitaniumPaths.InstanceSuffix(isolatedPath);
        var receiverOnly = e.Args.Contains("--receive-search");
        instance = new Mutex(true, $@"Local\{WorkspaceChannel.Family}.{suffix}", out var first);
        if (!first)
        {
            if (!receiverOnly)
                await WorkspaceChannel.Send(suffix, isolatedPath, new(WorkspaceOperation.Activate), false,
                    message => WorkspaceLog("IPC", message));
            Shutdown();
            return;
        }

        DiagnosticLog.Initialize(TitaniumPaths.SearchSettings(isolatedPath), workspace: true);
        _ = WorkspaceChannel.Listen(suffix, Receive, message => WorkspaceLog("IPC", message), channel.Token);
        if (receiverOnly)
        {
            bootstrap = new() { Interval = TimeSpan.FromSeconds(12) };
            bootstrap.Tick += (_, _) => { bootstrap.Stop(); if (workspaceWindow is null) Shutdown(); };
            bootstrap.Start();
            return;
        }
        if (OpenWorkspace() is null) { Shutdown(1); return; }
        if (isolatedPath is null) LaunchSearch("--launcher");
    }

    private async Task<WorkspaceReply> Receive(WorkspaceRequest request)
    {
        try
        {
            if (request.Operation == WorkspaceOperation.Inspect)
            {
                var root = await Dispatcher.InvokeAsync(() => workspaceWindow?.SearchWorkspaceRoot ??
                    isolatedPath ?? ReadPreferences(false).Workspace ?? DefaultWorkspace);
                return new(true, await Task.Run(() => Workspace.InspectIntegrity(root)));
            }
            return await Dispatcher.InvokeAsync(() =>
            {
                if (request.Operation == WorkspaceOperation.Activate) return new WorkspaceReply(OpenWorkspace() is not null);
#if MERCURY_FULL
                if (request.Operation == WorkspaceOperation.SaveAssistantNote)
                {
                    if (request.Title is not { Length: > 0 and <= 160 } title ||
                        request.Body is not { Length: > 0 and <= 30000 } body)
                        return new(false, "The reply is empty or too large to save.");
                    var root = workspaceWindow?.SearchWorkspaceRoot ?? isolatedPath ?? ReadPreferences(false).Workspace ?? DefaultWorkspace;
                    if (!string.Equals(root, request.Workspace, StringComparison.OrdinalIgnoreCase))
                        return new(false, "The active workspace changed. Reopen Ask Mercury and try again.");
                    if (workspaceWindow is { } window) return window.SaveAssistantNote(title, body);
                    using var workspace = new Workspace(root);
                    workspace.CreateNote(title, body, null, null);
                    return new(true);
                }
#endif
                var valid = request switch
                {
                    { Operation: WorkspaceOperation.Open, Kind: SearchKind.Note or SearchKind.Project or SearchKind.Recording } => request.Id != Guid.Empty,
                    { Operation: WorkspaceOperation.Create, Kind: SearchKind.Note or SearchKind.Project } => request.Title is { Length: <= 160 } &&
                        !string.IsNullOrWhiteSpace(request.Title),
                    _ => false
                };
                return valid ? OpenWorkspace()?.ExecuteSearchRequest(request) ?? new(false, "The workspace could not be opened.") :
                    new(false, "Invalid workspace action.");
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            WorkspaceLog("IPC", error.GetType().Name);
            return new(false, error.Message);
        }
    }

    internal void ShowSearch() => LaunchSearch("--search");
    internal void ShowSearchSettings() => LaunchSearch("--settings");

    private bool LaunchSearch(string argument)
    {
        try
        {
            using var process = WorkspaceChannel.Start("Titanium.Search.exe", isolatedPath, argument);
            if (process is not null) return true;
        }
        catch (Exception error) when (error is IOException or Win32Exception or InvalidOperationException)
        { WorkspaceLog("Search startup", error.GetType().Name); }
        if (argument != "--launcher")
            MessageBox.Show("Titanium.Search.exe is unavailable in this installation.", "Mercury Search");
        return false;
    }

    internal static void WorkspaceLog(string category, string message) => DiagnosticLog.Log("Information", category, message);
    private Preferences ReadPreferences(bool notify)
    {
        var preferences = new Preferences();
        try
        {
            if (isolatedPath is null && File.Exists(PreferencesPath))
            {
                preferences = LocalFiles.Read<Preferences>(PreferencesPath);
                // Older releases stored the user's appearance as a single Dark flag.
                if (preferences.Ui is null)
                    preferences = preferences with { Ui = new(Scheme: preferences.Dark ? "Dark" : "Light") };
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            WorkspaceLog("Preferences", ex.GetType().Name);
            if (notify) MessageBox.Show($"Could not read Mercury preferences.\n\n{ex.Message}", "Mercury",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        return preferences;
    }

    private MainWindow? OpenWorkspace()
    {
        if (workspaceWindow is { } existing)
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return existing;
        }
        var preferences = ReadPreferences(true);
        var path = isolatedPath ?? preferences.Workspace ?? DefaultWorkspace;
        while (true)
        {
            Workspace? workspace = null;
            try
            {
                workspace = new Workspace(path);
#if MERCURY_FULL
                if (isolatedPath is not null) AiFolder = Path.Combine(workspace.Root, ".ai-test");
#endif
                if (isolatedPath is null && !string.Equals(path, preferences.Workspace, StringComparison.OrdinalIgnoreCase))
                {
                    preferences = preferences with { Workspace = workspace.Root };
                    SavePreferences(preferences);
                }
                if (!loadedWorkspaceResources)
                {
                    Resources.MergedDictionaries.Add(new() { Source = new Uri("/Titanium;component/Views/Styles.xaml", UriKind.Relative) });
                    Resources.MergedDictionaries.Add(new() { Source = new Uri("/Titanium;component/Views/Menus.xaml", UriKind.Relative) });
                    loadedWorkspaceResources = true;
                }
                var window = new MainWindow(workspace, preferences, isolatedPath is not null);
                workspaceWindow = window;
                MainWindow = window;
                window.Closed += (_, _) => { workspaceWindow = null; MainWindow = null; Shutdown(); };
                window.Show();
                return window;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                workspace?.Dispose();
                if (isolatedPath is not null)
                {
                    Console.Error.WriteLine(ex.Message);
                    return null;
                }
                var choice = MessageBox.Show($"Mercury could not open this workspace.\n\n{path}\n\n{ex.Message}\n\nChoose another workspace?",
                    "Open workspace", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                var picker = new OpenFolderDialog { Title = "Choose a Mercury workspace or an empty folder" };
                if (choice != MessageBoxResult.Yes || picker.ShowDialog() != true)
                    return null;
                path = picker.FolderName;
            }
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        channel.Cancel();
        instance?.Dispose();
        base.OnExit(e);
    }
}
