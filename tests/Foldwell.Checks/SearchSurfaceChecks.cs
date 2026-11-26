using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Foldwell.Search;

namespace Foldwell.Checks;

internal static partial class Program
{
    private static void SearchSurfaceChecks(string temp, string shots)
    {
        // Render the production controls offscreen. The fixture never reads or writes the system clipboard.
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        Directory.CreateDirectory(shots);
        var desktop = new SearchCatalog().GetApplications();
        var appNames = new[] { "Apple Music", "Calculator", "Calendar", "Camera", "Clock", "File Explorer", "Google Chrome",
            "Microsoft Edge", "Microsoft Store", "Notepad", "Paint", "Photos", "Roblox", "Settings", "Terminal", "Visual Studio Code" };
        var apps = desktop.Where(item => appNames.Contains(item.Title, StringComparer.OrdinalIgnoreCase)).ToArray();
        Check(apps.Length >= 8, "Windows shell returned the installed fixture applications");
        var music = apps.First(item => item.Title == "Apple Music");
        var calculator = apps.First(item => item.Title == "Calculator");
        var profile = new SearchProfile(Path.Combine(temp, "profile"));
        for (var i = 0; i < 4; i++) profile.Record("cal", calculator.Id);
        profile.Record("apple music", music.Id);
        profile = new SearchProfile(Path.Combine(temp, "profile"));

        var folder = Directory.CreateDirectory(Path.Combine(temp, "Documents", "Project Files")).FullName;
        var files = new[] { "Project brief.txt", "Project timeline.csv", "Project handoff.md", "Project notes.txt", "Project sources.txt" }
            .Select(name =>
            {
                var path = Path.Combine(folder, name);
                File.WriteAllText(path, "Titanium Search quality assurance fixture.");
                return WindowsCatalog.FileItem(path, false);
            }).Prepend(WindowsCatalog.FileItem(folder, true)).ToArray();
        var window = new SearchWindow(profile, _ => Task.FromResult(new ToolResult(false)),
            _ => Task.FromResult(new ToolResult(false)), () => temp, () => true, () => { }, false)
        { MaxWidth = 1440, MaxHeight = 900 };

        const BindingFlags member = BindingFlags.NonPublic | BindingFlags.Instance;
        var type = typeof(SearchWindow);
        void Set(string name, object value) => type.GetField(name, member)!.SetValue(window, value);
        object? Call(string name, params object[] values) => type.GetMethod(name, member)!.Invoke(window, values);
        void Mode(string name, bool opening = false)
        {
            var mode = type.GetNestedType("SearchMode", BindingFlags.NonPublic)!;
            Call("ChangeMode", Enum.Parse(mode, name), opening);
        }
        T Control<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
        var input = Control<TextBox>("Input");
        var nav = Control<ItemsControl>("Navigation");
        var grid = Control<ListBox>("Apps");
        var list = Control<ListBox>("Results");
        var pill = Control<Grid>("Capsule");
        var panel = Control<Border>("ResultPanel");
        var surface = Control<StackPanel>("Surface");
        window.Content = null;
        var backdrop = new LinearGradientBrush(Color.FromRgb(38, 48, 67), Color.FromRgb(96, 108, 132), 28);
        var host = new Grid { Background = backdrop };
        host.Resources.MergedDictionaries.Add(window.Resources);
        surface.VerticalAlignment = VerticalAlignment.Top;
        host.Children.Add(new Border { Padding = new Thickness(0, 34, 0, 0), Child = surface });
        Set("state", Enum.Parse(type.GetNestedType("OverlayState", BindingFlags.NonPublic)!, "Open"));
        Set("reducedMotion", true);
        Set("catalogReady", true);
        Set("applicationsReady", true);
        Set("snapshot", apps.Concat(files).Concat(Tools.BuiltIns).ToArray());
        Set("session", new CancellationTokenSource());
        Set("recentFiles", files.Where(item => item.Kind == SearchKind.File).ToArray());
        Set("recentReadAt", DateTimeOffset.UtcNow);

        void Layout(int desktopWidth)
        {
            var width = Math.Min(desktopWidth, 858);
            host.Measure(new Size(width, 595));
            host.Arrange(new Rect(0, 0, width, 595));
            host.UpdateLayout();
        }
        void Shot(string name)
        {
            var width = (int)host.ActualWidth;
            var height = (int)host.ActualHeight;
            var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            image.Render(host);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var output = File.Create(Path.Combine(shots, name + ".png"));
            encoder.Save(output);
        }
        SearchItem Selected()
        {
            var row = list.SelectedItem ?? throw new InvalidOperationException("No selected result.");
            var ranked = (RankedItem)row.GetType().GetProperty("Ranked")!.GetValue(row)!;
            return ranked.Item;
        }
        Button FirstButton(DependencyObject parent)
        {
            if (parent is Button button) return button;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                if (VisualTreeHelper.GetChild(parent, i) is FrameworkElement child &&
                    (child is Button || VisualTreeHelper.GetChildrenCount(child) > 0))
                    return FirstButton(child);
            throw new InvalidOperationException("No navigation button was realized.");
        }
        void Until(Func<bool> condition, string name)
        {
            for (var i = 0; i < 120; i++)
            {
                Pump(20);
                if (condition()) { Check(true, name); return; }
            }
            Check(false, name);
        }

        try
        {
            Mode("Universal", opening: true);
            Layout(1440);
            Check(nav.Visibility == Visibility.Visible && nav.Items.Count == 3 && list.Visibility == Visibility.Collapsed,
                "Fresh activation shows exactly three universal navigation options");
            Check(new[] { Key.F1, Key.F2, Key.F3 }.Select(key => Call("ModeForKey", key, ModifierKeys.None)?.ToString())
                .SequenceEqual(new[] { "Applications", "Files", "Clipboard" }), "F1, F2 and F3 map to the three navigation modes");
            Check(Call("ModeForKey", Key.D1, ModifierKeys.Control)?.ToString() == "Applications" &&
                Call("ModeForKey", Key.VolumeUp, ModifierKeys.None)?.ToString() == "Universal", "Ctrl+1 is supported and volume keys do not map to a mode");
            profile.Update(options => options with { ControlModeShortcuts = false });
            Check(Call("ModeForKey", Key.D1, ModifierKeys.Control)?.ToString() == "Universal", "Ctrl+number navigation can be disabled");
            profile.Update(options => options with { ControlModeShortcuts = true });
            Shot("01-universal-navigation");

            var applications = FirstButton(nav.ItemContainerGenerator.ContainerFromIndex(0));
            ((IInvokeProvider)new ButtonAutomationPeer(applications)).Invoke();
            Pump(30);
            Layout(1440);
            Until(() => SearchDiagnostics.CachedIcons >= 8, "Application grid loads original Windows shell icons");
            Layout(1440);
            Check(panel.ActualWidth / pill.ActualWidth is >= 1.5 and <= 1.8 && grid.Items.Count >= 2,
                "Applications opens a wider multi-band icon grid below the compact pill");
            Shot("02-applications");
            input.Text = "cal";
            Layout(1440);
            var selectedApp = type.GetField("selectedApp", member)!.GetValue(window)!;
            var rank = (RankedItem)selectedApp.GetType().GetProperty("Ranked")!.GetValue(selectedApp)!;
            Check(rank.Item.Id == calculator.Id && grid.Items.Count > 0, "Typing cal filters the grid and selects the personalized best match");
            Shot("03-filtered-applications");

            Mode("Universal", opening: true);
            input.Text = "Apple Music";
            Until(() => list.Items.Count > 0 && Selected().Id == music.Id, "Direct universal typing selects Apple Music in the ranked list");
            Check(grid.Visibility == Visibility.Collapsed && nav.Visibility == Visibility.Collapsed,
                "Universal results use the vertical list");
            Layout(1440);
            Shot("04-universal-results");
            input.Text = "Mercury Search settings";
            Until(() => list.Items.Count > 0 && Selected().Action is LauncherControl { Action: LauncherAction.Settings },
                "Native commands remain available through direct search");

            Mode("Universal", opening: true);
            Mode("Files");
            Layout(1440);
            Check(list.Items.Count == 5 && Selected().Action is OpenPath { Folder: false }, "Files mode opens with recent document rows");
            input.Text = "Project";
            Until(() => list.Items.Count >= 5 && Selected().Detail.Contains("Project Files"),
                "File matches carry type and location enrichment");
            Until(() => list.SelectedItem is { } row && row.GetType().GetProperty("Icon")!.GetValue(row) is BitmapSource,
                "File list loads original Windows shell icons");
            Layout(1440);
            Shot("05-files");

            // Enter Clipboard through the same mode transition, then replace loading with the disabled-state fixture
            // before the dispatcher can call Windows.
            Mode("Clipboard");
            Call("ClearClipboard");
            Set("clipboardStatus", "Clipboard history is off. Turn it on in Windows Clipboard settings to see copied items.");
            Set("clipboardCanOpenSettings", true);
            Call("RenderClipboard", false);
            Check(Control<Button>("ClipboardSettings").Visibility == Visibility.Visible, "Disabled clipboard history has a Windows Settings action");
            Layout(1440);
            var settings = Control<Button>("ClipboardSettings");
            Check(settings.TranslatePoint(new Point(0, settings.ActualHeight), panel).Y <= panel.ActualHeight - 4,
                "Clipboard settings action fits inside the panel");
            Shot("06-clipboard-disabled");

            foreach (var width in new[] { 768, 390 })
            {
                Mode("Universal", opening: true);
                window.MaxWidth = width;
                Mode("Applications");
                Layout(width);
                Until(() => grid.Items.Count >= 2 && panel.ActualWidth <= width - 44, $"Application grid reflows at {width} DIPs");
                Layout(width);
                Shot($"apps-{width}");
            }

            var launcher = Path.Combine(AppContext.BaseDirectory, "Titanium.Launcher.exe");
            Check(File.Exists(launcher), "Bundled native executable is available for a foreground-free launch fixture");
            var safeLauncher = Path.Combine(temp, "Titanium.Launcher-qa.exe");
            File.Copy(launcher, safeLauncher);
            var launchFixture = new SearchItem("qa:app", "Titanium QA launch fixture", "Test executable",
                SearchKind.Application, new OpenApplication(safeLauncher));
            Set("snapshot", apps.Append(launchFixture).ToArray());
            input.Text = launchFixture.Title;
            Call("Submit");
            Until(() => profile.Frequency(launchFixture.Id, DateTimeOffset.UtcNow) > 0 &&
                type.GetField("state", member)!.GetValue(window)?.ToString() == "Hidden",
                "Submitting the highlighted application launches the safe shell fixture and dismisses Search");
        }
        finally { Call("CancelWork"); window.Close(); }
    }
}
