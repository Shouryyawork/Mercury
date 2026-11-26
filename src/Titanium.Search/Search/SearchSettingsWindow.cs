using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Foldwell.Storage;
using Microsoft.Win32;

namespace Foldwell.Search;

internal sealed class SearchSettingsWindow : Window
{
    private static SearchSettingsWindow? current;
    private readonly SearchProfile profile;
    private readonly LauncherActivation activation;
    private readonly Func<Task<WorkspaceReply>> inspect;
    private readonly StackPanel body = new() { Margin = new Thickness(24, 18, 24, 22) };
    private readonly TextBlock message = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,12,0,0) };
    private bool developer;
    private int revision;
    private readonly Brush fieldFace, fieldRim, secondaryText;

    internal static void Open(SearchProfile profile, LauncherActivation activation, Func<Task<WorkspaceReply>> inspect, bool developer, Action dismissed)
    {
        if (current is null)
        {
            current = new(profile, activation, inspect);
            current.Closed += (_, _) => { current = null; dismissed(); };
        }
        current.Display(developer);
        current.Show();
        current.Activate();
    }

    private SearchSettingsWindow(SearchProfile profile, LauncherActivation activation, Func<Task<WorkspaceReply>> inspect)
    {
        this.profile = profile;
        this.activation = activation;
        this.inspect = inspect;
        Width = Math.Min(670, SystemParameters.WorkArea.Width);
        Height = Math.Min(640, SystemParameters.WorkArea.Height);
        MinWidth = 380;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var contrast = SystemParameters.HighContrast;
        var dark = MercuryMaterial.SystemDark;
        MercuryMaterial.ApplyUtility(this, dark);
        fieldFace = contrast ? SystemColors.ControlBrush : MercuryMaterial.Solid(MercuryMaterial.Raised(dark));
        fieldRim = contrast ? SystemColors.WindowTextBrush : MercuryMaterial.Rim(dark);
        secondaryText = contrast ? Foreground : MercuryMaterial.Solid(MercuryMaterial.Muted(dark));
        Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
    }

    private void Display(bool diagnostics)
    {
        developer = diagnostics;
        revision++;
        Title = diagnostics ? "Mercury Search diagnostics" : "Mercury Search settings";
        body.Children.Clear();
        body.Children.Add(new TextBlock { Text = diagnostics ? "Search diagnostics" : "Mercury Search",
            FontSize = 24, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 14) });
        if (diagnostics) Diagnostics(); else Preferences();
        message.Text = "";
        body.Children.Add(message);
    }

    private void Preferences()
    {
        var options = profile.Options;
        var shortcut = Field("Activation shortcut", options.Shortcut);
        Label("Use modifiers with a letter, function key or Space. Current registration · " + activation.HotkeyStatus);
        var learn = Toggle("Learn from the results I open", options.Personalization);
        var glass = Toggle("Use translucent search glass", options.Translucent);
        var modeKeys = Toggle("Use Ctrl+1, Ctrl+2 and Ctrl+3 for Search modes", options.ControlModeShortcuts);
        var services = Field("Service shortcuts · one name | HTTPS address | keywords per line",
            string.Join(Environment.NewLine, (options.Services ?? SearchProfile.DefaultServices)
                .Where(s => s is not null).Select(s => $"{s.Name} | {s.Address} | {s.Keywords}")));
        services.AcceptsReturn = true;
        services.MinHeight = 64;
        Button("Save search settings", () =>
        {
            var items = new List<ServiceShortcut>();
            foreach (var line in services.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var fields = line.Split('|', StringSplitOptions.TrimEntries);
                if (fields.Length is < 2 or > 3 || fields[0].Length == 0 || !OpenService.Valid(fields[1]))
                    throw new ArgumentException("Each service needs a name and an HTTPS address without credentials.");
                items.Add(new(fields[0], fields[1], fields.Length == 3 ? fields[2] : ""));
            }
            var key = shortcut.Text.Trim();
            var previous = profile.Options.Shortcut;
            var rebind = !string.Equals(key, activation.HotkeyStatus, StringComparison.OrdinalIgnoreCase);
            if (rebind && !activation.Register(key)) throw new ArgumentException("That shortcut is invalid or already in use.");
            try { profile.Update(o => o with { Shortcut = key, Services = items.ToArray(), Personalization = learn.IsChecked == true, Translucent = glass.IsChecked == true, ControlModeShortcuts = modeKeys.IsChecked == true }); }
            catch { if (rebind) activation.Register(previous); throw; }
            message.Text = "Settings saved.";
        });
        var stats = profile.Inspect();
        Label($"Personalization history · {stats.QueryMappings} query/result pairs · {stats.Items} distinct results · {stats.Bytes:N0} bytes");
        Button("Reset search history", () =>
        {
            if (MessageBox.Show(this, "Clear all learned result rankings on this device?", Title,
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            profile.Reset();
            Display(false);
        });
    }

    private void Diagnostics()
    {
        var metrics = SearchDiagnostics.Metrics;
        using var process = Process.GetCurrentProcess();
        var version = typeof(SearchApp).Assembly.GetName().Version;
        Label($"Mercury {version} · {RuntimeInformation.ProcessArchitecture} · {RuntimeInformation.FrameworkDescription} · Windows {Environment.OSVersion.Version}");
        var build = Path.Combine(AppContext.BaseDirectory, "mercury-build.txt");
        Label(File.Exists(build) ? File.ReadAllText(build) : "Build metadata unavailable for this development output.");
        Label($"Search working set {process.WorkingSet64 / 1048576d:F1} MiB · private bytes {process.PrivateMemorySize64 / 1048576d:F1} MiB");
        Label(SearchDiagnostics.Renderer);
        Label(SearchDiagnostics.Timings);
        Label($"Icon cache · {SearchDiagnostics.CachedIcons} images · {SearchDiagnostics.IconHits} hits · {SearchDiagnostics.IconMisses} extraction requests");
        Label($"Local catalog · {metrics.Apps} apps · {metrics.Workspace} workspace entries · {metrics.LocalFiles} file and folder entries · {metrics.SourceBytes:N0} workspace source bytes · {metrics.BuildMs:F1} ms refresh");
        Label($"Windows index · {metrics.WindowsStatus} · {metrics.WindowsResults} returned · {metrics.WindowsMs:F1} ms. Local rank · {metrics.RankMs:F2} ms");
        Label("Ranking inspector\n" + (metrics.RankSummary.Length == 0 ? "Run a search to see candidate scores." : metrics.RankSummary));
        Label($"Activation · {activation.HotkeyStatus} · Copilot · {activation.CopilotStatus}");
        Button("Sample CPU and GPU", async () =>
        {
            var generation = revision;
            using var resource = Process.GetCurrentProcess();
            var cpu = resource.TotalProcessorTime;
            var watch = Stopwatch.StartNew();
            await Task.Delay(600);
            var percent = (resource.TotalProcessorTime - cpu).TotalMilliseconds / watch.Elapsed.TotalMilliseconds / Environment.ProcessorCount * 100;
            var gpu = await Task.Run(() => SampleGpu(Environment.ProcessId));
            if (revision == generation) message.Text = $"Sample at {DateTimeOffset.Now:T} · CPU {percent:F2}% of system · GPU {gpu}";
        });
        Button("Check workspace integrity", async () =>
        {
            var generation = revision;
            var result = await inspect();
            if (generation == revision) message.Text = result.Success ? result.Message : $"Integrity check failed · {result.Message}";
            SearchDiagnostics.Log(result.Success ? "Information" : "Error", "Workspace integrity",
                result.Success ? "Check completed" : "Check failed");
        });
        var options = profile.Options;
        Label($"Search configuration · personalization {options.Personalization} · translucent glass {options.Translucent} · {(options.Services ?? SearchProfile.DefaultServices).Length} service shortcuts · 0 agent hosts");
        var definitions = string.Join(Environment.NewLine, Tools.Definitions.Select(d =>
            $"{d.Parameters.Name}({string.Join(", ", d.Parameters.GetProperties().Select(p => p.PropertyType.Name + " " + p.Name))}) · {d.Permission}\n{d.Description}"));
        body.Children.Add(new Expander { Header = "Tool parameters and permissions", Content = new TextBlock
            {Text = definitions, TextWrapping = TextWrapping.Wrap}, Margin = new Thickness(0,10,0,6) });
        Label("Local storage · Markdown notes, JSON metadata, WAV recordings. Search preferences and hashed selection history use separate JSON files.");
        var filter = Field("Filter diagnostic events", "");
        var log = new TextBox { IsReadOnly = true, AcceptsReturn = true, Height = 134, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        AutomationProperties.SetName(log, "Diagnostic events");
        body.Children.Add(log);
        var events = SearchDiagnostics.Read();
        void Filter() => log.Text = string.Join(Environment.NewLine, events.Select(e =>
            $"{e.Time.ToLocalTime():yyyy-MM-dd HH:mm:ss zzz}  {e.Severity}  {e.Category}  {e.Event}")
            .Where(line => line.Contains(filter.Text, StringComparison.OrdinalIgnoreCase)));
        filter.TextChanged += (_, _) => Filter();
        Filter();
        Button("Export filtered logs", () =>
        {
            var save = new SaveFileDialog { FileName = "Mercury diagnostics.txt", Filter = "Text file|*.txt" };
            if (save.ShowDialog(this) == true) File.WriteAllText(save.FileName, log.Text);
        });
        Button("Refresh diagnostics", () => Display(developer));
    }

    internal static string SampleGpu(int processId)
    {
        object? locator = null, service = null, rows = null;
        try
        {
            locator = Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator", true)!);
            service = ((dynamic)locator!).ConnectServer(".", @"root\cimv2");
            rows = ((dynamic)service).ExecQuery($"SELECT UtilizationPercentage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine WHERE Name LIKE 'pid_{processId}[_]%'");
            long? busiest = null;
            var count = (int)((dynamic)rows).Count;
            for (var i = 0; i < count; i++)
            {
                object row = ((dynamic)rows).ItemIndex(i);
                try
                {
                    object properties = ((dynamic)row).Properties_;
                    try
                    {
                        object counter = ((dynamic)properties).Item("UtilizationPercentage");
                        try { busiest = Math.Max(busiest ?? 0, Convert.ToInt64(((dynamic)counter).Value)); }
                        finally { Marshal.ReleaseComObject(counter); }
                    }
                    finally { Marshal.ReleaseComObject(properties); }
                }
                finally { Marshal.ReleaseComObject(row); }
            }
            return busiest is null ? "no process engine sample" : $"{busiest}% busiest engine";
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        { return $"counter unavailable ({error.GetType().Name}, 0x{error.HResult:X8})"; }
        finally { foreach (var obj in new[] { rows, service, locator }) if (obj is not null && Marshal.IsComObject(obj)) Marshal.ReleaseComObject(obj); }
    }

    private void Label(string text) => body.Children.Add(new TextBlock
        {Text = text, Foreground = secondaryText, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 4)});
    private TextBox Field(string title, string value)
    {
        Label(title);
        var field = new TextBox { Text = value, Padding = new Thickness(9, 6, 9, 6), MinHeight = 34,
            Background = fieldFace, Foreground = Foreground, BorderBrush = fieldRim, CaretBrush = Foreground };
        AutomationProperties.SetName(field,title);
        body.Children.Add(field);
        return field;
    }
    private CheckBox Toggle(string name, bool value)
    {
        var box = new CheckBox { Content = name, IsChecked = value, Foreground = Foreground, Margin = new Thickness(0,8,0,2) };
        body.Children.Add(box);
        return box;
    }
    private void Button(string label, Action click)
    {
        var button = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(12,6,12,6), Margin = new Thickness(0,8,0,2), MinHeight = 34,
            Foreground = Foreground, Background = fieldFace, BorderBrush = fieldRim };
        button.Click += (_, _) =>
        {
            try { click(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            { message.Text = e.Message; }
        };
        body.Children.Add(button);
    }

}
