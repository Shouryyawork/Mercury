using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Foldwell.Storage;
#if MERCURY_FULL
using Titanium.Intelligence;
#endif

namespace Foldwell.Search;

internal static class SearchEntryPoint
{
    [STAThread]
    private static void Main(string[] args)
    {
        var entry = Stopwatch.GetTimestamp();
#if MERCURY_FULL
        if (args is ["--intelligence-broker"]) { RunIntelligenceBroker(); return; }
#endif
        SearchApp.RunSearch(entry);
    }

#if MERCURY_FULL
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void RunIntelligenceBroker() => Environment.ExitCode = IntelligenceChannel.RunBroker();
#endif
}

public partial class SearchApp : Application
{
    private LauncherActivation? activation;
    private SearchProfile? profile;
    private SearchWindow? search;
    private Mutex? instance;
    private string? isolatedPath;
    private string suffix = "";
    private long managedEntry;
    private long startup;
    private long lastCopilot;
    private bool exiting;
    internal bool KeepsSearchResident => !exiting;
    private bool qaScreen;
    private string? knownWorkspace;
    private bool reducedMotion = true;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal static void RunSearch(long entry)
    {
        // Capture the first managed timestamp before constructing the WPF Application.
        var app = new SearchApp { managedEntry = entry };
        app.InitializeComponent();
        app.Run();
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        startup = Stopwatch.GetTimestamp();
        base.OnStartup(e);
        isolatedPath = TitaniumPaths.IsolatedWorkspace(e.Args);
        suffix = TitaniumPaths.InstanceSuffix(isolatedPath);
        var args = e.Args.Skip(isolatedPath is null ? 0 : 2).ToArray();
        qaScreen = isolatedPath is not null && args.Contains("--qa-screen");
        var uri = args.FirstOrDefault(x => x.StartsWith("titanium-search:", StringComparison.OrdinalIgnoreCase));
        if (uri is not null && (!Uri.TryCreate(uri, UriKind.Absolute, out var address) ||
            address.Host.Length != 0 || !address.Query.Equals("?state=Tap", StringComparison.OrdinalIgnoreCase)))
        { Shutdown(); return; }
        var action = uri is not null ? Activation.Copilot : args.Contains("--settings") ? Activation.Settings :
            args.Contains("--diagnostics") ? Activation.Diagnostics : args.Contains("--launcher") ? Activation.Standby : Activation.Search;
#if MERCURY_FULL
        if (uri is null && args.Contains("--assistant")) action = Activation.Assistant;
#endif

        instance = new Mutex(true, @"Local\Titanium.Search." + suffix, out var first);
        if (!first)
        {
            bool sent = action == Activation.Standby;
            for (var attempt = 0; attempt < 40 && !sent; attempt++)
            {
                sent = LauncherActivation.Forward(suffix, action);
                if (!sent) await Task.Delay(25);
            }
            Shutdown(sent ? 0 : 1);
            return;
        }
        var folder = TitaniumPaths.SearchSettings(isolatedPath);
        DiagnosticLog.Initialize(folder);
        DispatcherUnhandledException += (_, failure) => SearchDiagnostics.Log("Critical", "Search process",
            $"{failure.Exception.GetType().Name} · 0x{failure.Exception.HResult:X8}");
        var settingsStart = Stopwatch.GetTimestamp();
        profile = new SearchProfile(folder);
        var settingsMs = Stopwatch.GetElapsedTime(settingsStart).TotalMilliseconds;
        var listenerStart = Stopwatch.GetTimestamp();
        activation = new LauncherActivation(suffix, Activate);
        if (!activation.Register(profile.Options.Shortcut))
            SearchDiagnostics.Log("Warning", "Activation", "Fallback shortcut could not be registered");
        SearchDiagnostics.Stage("Activation listener", listenerStart);
        SearchDiagnostics.Log("Information", "Startup",
            $"Process to managed entry ~{ProcessToManaged():F1} ms · WPF Application {Stopwatch.GetElapsedTime(managedEntry, startup).TotalMilliseconds:F1} ms · Search settings {settingsMs:F1} ms");
        if (action == Activation.Standby)
        {
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (exiting) return;
                var window = PrepareSearch();
                window.Prepare();
                _ = WarmSearch(window);
            }, DispatcherPriority.Background);
            return;
        }
        Activate(action, managedEntry);
    }

    private double ProcessToManaged()
    {
        using var process = Process.GetCurrentProcess();
        return Math.Max(0, (DateTime.UtcNow - process.StartTime.ToUniversalTime()).TotalMilliseconds -
            Stopwatch.GetElapsedTime(managedEntry).TotalMilliseconds);
    }

    private SearchWindow PrepareSearch()
    {
        if (search is not null) return search;
        var start = Stopwatch.GetTimestamp();
        search = new SearchWindow(profile!, ExecuteWorkspace, ExecuteLauncher, CurrentWorkspace,
            () => !SystemParameters.ClientAreaAnimation || reducedMotion, () => { }, qaScreen
#if MERCURY_FULL
            , () => isolatedPath ?? ReadPreferences().Workspace ?? TitaniumPaths.DefaultWorkspace, SaveAssistantNote
#endif
            );
        SearchDiagnostics.Stage("WPF Search controls", start);
        return search;
    }

    private async Task PreparePreferences()
    {
        var prefs = await Task.Run(ReadPreferences);
        knownWorkspace = prefs.Workspace;
        reducedMotion = prefs.Ui?.ReducedMotion == true;
    }

    private void Activate(Activation action, long received)
    {
        if (exiting || profile is null || activation is null) return;
        if (action == Activation.Copilot)
        {
            var now = Stopwatch.GetTimestamp();
            if (lastCopilot != 0 && Stopwatch.GetElapsedTime(lastCopilot, now).TotalMilliseconds < 140)
            {
                SearchDiagnostics.Log("Information", "Activation", "Coalesced Copilot bounce");
                return;
            }
            lastCopilot = now;
        }
        switch (action)
        {
            case Activation.Assistant:
#if MERCURY_FULL
                _ = OpenAssistantAsync();
#endif
                break;
            case Activation.Settings:
            case Activation.Diagnostics:
                OpenSettings(action == Activation.Diagnostics);
                break;
            default:
                var cold = search?.IsPrepared != true;
                var window = PrepareSearch();
                var opening = window.Toggle(received, cold);
                SearchDiagnostics.Log("Information", "Activation", $"{action} · {(opening ? "opened" : "dismissed")}");
                if (opening) _ = WarmSearch(window);
                break;
        }
    }

#if MERCURY_FULL
    private async Task OpenAssistantAsync()
    {
        await PreparePreferences();
        if (!exiting) PrepareSearch().OpenAssistant();
    }
#endif

    private async Task WarmSearch(SearchWindow window)
    {
        await PreparePreferences();
        if (!exiting) window.WarmResources();
    }

    private sealed record SearchUi(bool ReducedMotion);
    private sealed record WorkspacePreferences(string? Workspace = null, SearchUi? Ui = null);

    private WorkspacePreferences ReadPreferences()
    {
        if (isolatedPath is not null || !File.Exists(TitaniumPaths.PreferencesPath)) return new();
        try { return LocalFiles.Read<WorkspacePreferences>(TitaniumPaths.PreferencesPath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SearchDiagnostics.Log("Warning", "Preferences", error.GetType().Name);
            return new();
        }
    }

    private string CurrentWorkspace() => isolatedPath ?? knownWorkspace ?? TitaniumPaths.DefaultWorkspace;

    private Task<WorkspaceReply> Send(WorkspaceRequest request) => WorkspaceChannel.Send(suffix, isolatedPath, request, true,
        message => SearchDiagnostics.Log("Information", "Workspace IPC", message));

#if MERCURY_FULL
    private async Task<string?> SaveAssistantNote(string root, string title, string body)
    {
        var reply = await Send(new(WorkspaceOperation.SaveAssistantNote, Title: title, Body: body, Workspace: root));
        return reply.Success ? null : reply.Message ?? "Mercury Notes could not save the reply.";
    }
#endif

    private async Task<ToolResult> ExecuteWorkspace(ToolRequest action)
    {
        var reply = await Send(action switch
        {
            OpenEntry entry => new(WorkspaceOperation.Open, entry.Kind, entry.Id),
            CreateEntry entry => new(WorkspaceOperation.Create, entry.Kind, Title: entry.Title),
            _ => throw new ArgumentException("Invalid workspace action.")
        });
        return new(reply.Success, reply.Message, !reply.Success);
    }

    private async Task<ToolResult> ExecuteLauncher(LauncherAction action)
    {
        switch (action)
        {
            case LauncherAction.Workspace:
                var reply = await Send(new(WorkspaceOperation.Activate));
                return new(reply.Success, reply.Message, !reply.Success);
            case LauncherAction.Settings:
            case LauncherAction.Diagnostics:
                OpenSettings(action == LauncherAction.Diagnostics);
                return new(true);
            case LauncherAction.Exit:
                _ = Dispatcher.InvokeAsync(() => { exiting = true; Shutdown(); });
                return new(true);
            default:
                return new(false);
        }
    }

    private void OpenSettings(bool diagnostics)
    {
        search?.Dismiss(immediate: true, restoreFocus: false);
        SearchSettingsWindow.Open(profile!, activation!, () => Send(new(WorkspaceOperation.Inspect)), diagnostics,
            () => { if (search is { } window) _ = WarmSearch(window); });
    }

    protected override void OnExit(ExitEventArgs e)
    {
        activation?.Dispose();
        instance?.Dispose();
        base.OnExit(e);
    }
}
