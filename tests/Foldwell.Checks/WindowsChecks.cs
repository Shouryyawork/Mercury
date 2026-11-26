using System.Diagnostics;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Foldwell.Search;
using System.Windows.Threading;
using Foldwell.Storage;

namespace Foldwell.Checks;

internal static partial class Program
{
    private static void UiChecks(string temp, string shots)
    {
        Directory.CreateDirectory(shots);
        var app = CreateTestApplication();
        var empty = new MainWindow(new Workspace(Path.Combine(temp, "empty")), new Preferences(), isolated: true)
        {
            ShowInTaskbar = false, ShowActivated = false
        };
        empty.Show();
        Shot(empty, shots, "01-first-run", 1380, 830);
        empty.Close();
        Pump();

        using var workspace = new Workspace(Path.Combine(temp, "Field notes"));
        var project = workspace.SaveProject(new Project(Guid.NewGuid(), "Field research", "Interviews, observations and follow-ups.", "sage", false));
        var folder = workspace.SaveFolder(new Folder(Guid.NewGuid(), project.Id, null, "Interviews"));
        var target = workspace.CreateNote("Capture setup", "Microphone distance and room tone.", null, null);
        var title = "Interview plan";
        var note = workspace.CreateNote(title, "## Before the visit\n\nConfirm access to the room and check the microphone.\n\n- [ ] Label the recording\n- [x] Print the questions\n\n| Topic | Time |\n| --- | --- |\n| Context | 10 min |\n| Follow-up | 15 min |", project.Id, folder.Id);
        workspace.CreateNote("Weekly review", $"What changed after the first interview?\n\n[Interview plan](note:{note.Info.Id:N})", project.Id, null);
        var other = workspace.SaveProject(new Project(Guid.NewGuid(), "Workshop", "Bench logs and build decisions.", "clay", false));
        workspace.CreateNote("Bench log", "Check the bracket alignment before tightening the fixture.", other.Id, null);
        var demo = workspace.BeginCapture("Interview room test", project.Id, note.Info.Id);
        var samples = new byte[Foldwell.Audio.PcmWave.SampleRate * 12 * sizeof(short)];
        for (var sample = 0; sample < samples.Length / sizeof(short); sample++)
        {
            var t = (double)sample / Foldwell.Audio.PcmWave.SampleRate;
            var value = (short)(Math.Sin(t * 2 * Math.PI * 165) * Math.Pow(Math.Sin(t * 2.1), 4) * 15500);
            BinaryPrimitives.WriteInt16LittleEndian(samples.AsSpan(sample * sizeof(short)), value);
        }
        using (var wave = workspace.OpenCapturePart(demo)) wave.Append(samples, samples.Length);
        var voice = workspace.CompleteCapture(demo)!;
        workspace.SaveRecording(voice with { Created = DateTimeOffset.Now.AddDays(-8) });

        var window = new MainWindow(workspace, new Preferences(Volume: 0), isolated: true) { ShowInTaskbar = false, ShowActivated = false };
        window.Show();
        Shot(window, shots, "02-library-wide", 1380, 830);
        Check(window.FindName("GraphPane") is null, "Desktop does not create the graph before it is opened");
        Check(window.ExecuteSearchRequest(new(WorkspaceOperation.Open, SearchKind.Project, project.Id)).Success &&
            Get<Button>(window, "ProjectAssistantButton").IsVisible, "Project overview exposes a scoped conversation");
        Shot(window, shots, "16-project-overview", 1180, 780);
        Click(Get<Button>(window, "AllNav"));
        Pump();
        Check(Get<FrameworkElement>(window, "FilesPane").IsVisible && !Get<FrameworkElement>(window, "InspectPane").IsVisible &&
              Get<TextBox>(window, "SearchBox").IsVisible, "Wide Library shows files and search with the recorder closed");
        Click(Buttons(window).First(button => Equals(AutomationProperties.GetName(button), title)));
        Pump();
        Check(Get<TextBox>(window, "TitleBox").Text == title, "Grid card opens a note tab");
        foreach (var name in new[] { "JournalAddButton", "FormatButton", "PlanModeButton", "ReadTab", "NoteActionsButton" })
        {
            var control = Get<Button>(window, name);
            Check(control.IsVisible && control.ActualWidth >= 35 && control.ActualHeight >= 35,
                $"{name} has a full-size target while editing");
        }
        Get<TextBox>(window, "BodyBox").AppendText("\n\n[[Capture setup]]");
        Click(Get<Button>(window, "ReadTab"));
        Pump();
        Check(!Get<FrameworkElement>(window, "NoteComposeTools").IsVisible && Get<Button>(window, "EditTab").ActualWidth >= 50,
            "Read view keeps its Edit action visible and hides editing tools");
        var document = Get<RichTextBox>(window, "ReadViewer").Document;
        Check(document.Blocks.OfType<Table>().Single().RowGroups[0].Rows.Count == 3, "Native preview renders a Markdown table");
        var check = document.Blocks.OfType<List>().First().ListItems.First().Blocks.OfType<Paragraph>().First().Inlines
            .OfType<InlineUIContainer>().Select(container => container.Child).OfType<CheckBox>().Single();
        check.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, check));
        Pump();
        Check(workspace.Notes[note.Info.Id].Body.Contains("- [x] Label"), "Checklist toggle updates saved Markdown");
        Click(Get<Button>(window, "ToggleInspectorButton"));
        Pump();
        Check(Get<StackPanel>(window, "BacklinksList").Children.OfType<Button>().Any(button => AutomationProperties.GetName(button) == "Weekly review") &&
            Get<StackPanel>(window, "NoteAudioList").Children.OfType<Button>().Any(button => AutomationProperties.GetName(button) == voice.Title),
            "Inspector shows actual backlinks and associated audio");
        Check(Buttons(Get<StackPanel>(window, "OutgoingList")).Any(button => AutomationProperties.GetName(button) == target.Info.Title),
            "Typed wiki link appears under outgoing links");
        Shot(window, shots, "03-note-and-backlinks", 1380, 830);
        var wikiLink = Get<RichTextBox>(window, "ReadViewer").Document.Blocks.OfType<Paragraph>()
            .SelectMany(block => block.Inlines.OfType<Hyperlink>()).Single();
        wikiLink.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent, wikiLink));
        Pump();
        Check(Get<TextBox>(window, "TitleBox").Text == target.Info.Title, "Clicking a typed wiki link opens its note");
        Check(Buttons(Get<StackPanel>(window, "BacklinksList")).Any(button => AutomationProperties.GetName(button) == title),
            "Destination shows a backlink from the typed wiki link");
        Click(Buttons(window).First(button => AutomationProperties.GetName(button) == "Open graph"));
        Pump(360);
        var graph = Get<FrameworkElement>(window, "GraphPane");
        Check(graph.IsVisible && Buttons(graph).Any(button => AutomationProperties.GetName(button) == "Weekly review"), "Graph renders saved notes");
        Check(Get<TextBlock>(window, "GraphSummary").Text == "4 notes · 2 projects · 1 recording · 7 links" &&
              !Get<FrameworkElement>(window, "InspectPane").IsVisible &&
              !Get<FrameworkElement>(window, "WorkspaceTabs").IsVisible,
            "Graph workspace connects both note link formats and shows project and recording context");
        Shot(window, shots, "04-graph", 1380, 830);
        Click(Buttons(graph).Single(button => AutomationProperties.GetName(button) == "Capture setup"));
        Pump();
        Check(Get<TextBox>(window, "TitleBox").Text == "Capture setup", "Graph node opens linked note");
        Click(Buttons(window).First(button => AutomationProperties.GetName(button) == "Search workspace"));
        Get<TextBox>(window, "SearchBox").Text = "bracket alignment";
        Pump(250);
        Check(Get<TextBlock>(window, "ResultSummary").Text == "1 item", "Library search finds Markdown body text");
        Click(Get<Button>(window, "NotesTab"));
        Click(Get<Button>(window, "ListViewButton"));
        Pump();
        var list = Get<ListBox>(window, "EntryList");
        Check(list.IsVisible && list.Items.Count == 1, "List view displays the matching note");
        list.SelectedIndex = 0;
        var key = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, 0, Key.Enter)
            { RoutedEvent = Keyboard.KeyDownEvent };
        list.RaiseEvent(key);
        Pump();
        Check(Get<TextBox>(window, "TitleBox").Text == "Bench log", "Enter opens a selected entry");

        OpenWorkspaceMenuItem(window, "Recordings");
        Pump();
        Check(Get<ListBox>(window, "EntryList").Items.Count == 1, "Recording history shows saved recording");
        Get<ComboBox>(window, "DateFilter").SelectedIndex = 2;
        Pump();
        Check(Get<ListBox>(window, "EntryList").Visibility == Visibility.Collapsed, "Last 7 days excludes older audio");
        Get<ComboBox>(window, "DateFilter").SelectedIndex = 3;
        Pump();
        Check(Get<ListBox>(window, "EntryList").Items.Count == 1, "Last 30 days includes older audio");
        Get<ComboBox>(window, "DateFilter").SelectedIndex = 4;
        Get<DatePicker>(window, "DateFrom").SelectedDate = DateTime.Today.AddDays(-8);
        Get<DatePicker>(window, "DateTo").SelectedDate = DateTime.Today.AddDays(-8);
        Pump();
        Check(Get<ListBox>(window, "EntryList").Items.Count == 1, "Custom date range includes both endpoints");
        Get<ComboBox>(window, "DateFilter").SelectedIndex = 3;
        Shot(window, shots, "05-recording-history", 1024, 690);
        Shot(window, shots, "06-medium-window", 820, 620);
        Check(Get<FrameworkElement>(window, "ExpandedSidebar").IsVisible && !Get<FrameworkElement>(window, "InspectPane").IsVisible,
            "Laptop-width layout keeps folders visible and leaves the content clear of the inspector");
        Shot(window, shots, "07-compact-library", 390, 650);
        OpenHeaderMenuItem(window, "WorkspaceMenuButton", "Show backlinks");
        Pump();
        Check(Get<FrameworkElement>(window, "InspectPane").IsVisible &&
              !Get<FrameworkElement>(window, "MainPane").IsEnabled, "Compact backlinks panel opens over content");
        Shot(window, shots, "08-compact-backlinks", 390, 650);
        Click(Buttons(window).First(button => AutomationProperties.GetName(button) == "Hide right sidebar"));
        Shot(window, shots, "09-minimum-window", 380, 360);
        Check(Get<FrameworkElement>(window, "WindowContent").ActualWidth > 340 &&
              Get<ListBox>(window, "EntryList").ActualHeight > 65, "Independent minimum width and height keep history usable");
        Get<ListBox>(window, "EntryList").SelectedIndex = 0;
        Get<ListBox>(window, "EntryList").RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, 0, Key.Enter)
            { RoutedEvent = Keyboard.KeyDownEvent });
        Click(Get<Button>(window, "LoadRecordingButton"));
        Pump(220);
        Click(Get<Button>(window, "PlayPauseButton"));
        var seek = Get<Foldwell.Views.PlaybackWaveform>(window, "PositionSlider");
        seek.Value = 9;
        Pump();
        Check(seek.IsVisible && Get<TextBlock>(window, "PlaybackTime").Text == "00:09 / 00:12" && window.FindName("VolumeSlider") is null,
            "Playback waveform seeks to the chosen time while paused");
        Shot(window, shots, "13-playback-waveform", 1024, 690);
        Click(Buttons(window).Single(button => AutomationProperties.GetName(button) == "Close player"));
        SettingsChecks(window, shots);
        window.Close();
        Pump();

        var dark = new MainWindow(new Workspace(Path.Combine(temp, "Field notes")),
            new Preferences(Dark: true), isolated: true) { ShowInTaskbar = false, ShowActivated = false };
        dark.Show();
        Shot(dark, shots, "10-quiet-dark", 1380, 830);
        dark.Close();
        app.Shutdown();
    }

    private static Application CreateTestApplication()
    {
        // Start a plain WPF application so Foldwell.App.OnStartup never opens the live workspace.
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (var file in new[] { "Styles.xaml", "Menus.xaml" })
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/Titanium;component/Views/{file}", UriKind.Absolute)
            });
        }
        return app;
    }

    private static void SettingsChecks(MainWindow window, string shots)
    {
        Click(Buttons(Get<FrameworkElement>(window, "DocumentTabs"))
            .Single(button => AutomationProperties.GetName(button) == "Open Interview plan"));
        Click(Get<Button>(window, "ReadTab"));
        Pump();
        var editor = Get<TextBox>(window, "BodyBox");
        var reader = Get<RichTextBox>(window, "ReadViewer");
        var settings = Buttons(window).Single(button => AutomationProperties.GetName(button) == "Settings");
        Click(settings);
        Pump(160);
        var host = Get<ContentControl>(window, "SettingsHost");
        var workspace = Get<FrameworkElement>(window, "WorkspaceLayout");
        var modal = (Border)((Grid)host.Content).Children[0];
        var center = modal.TranslatePoint(new Point(modal.ActualWidth / 2, modal.ActualHeight / 2), host);
        Check(host.IsVisible && workspace.IsVisible && !workspace.IsEnabled && window.OwnedWindows.Count == 0 &&
              modal.ActualWidth < host.ActualWidth - 20 && modal.ActualHeight < host.ActualHeight - 20 &&
              Math.Abs(center.X - host.ActualWidth / 2) < 2 && Math.Abs(center.Y - host.ActualHeight / 2) < 2,
            "Settings centers a bounded dialog over the visible, blocked workspace");
        Shot(window, shots, "11-settings", 1380, 830);
        var scheme = Descendants<ComboBox>(host).Single(box => AutomationProperties.GetName(box) == "Base color scheme");
        scheme.SelectedItem = "Light";
        Pump();
        var document = reader.Document;
        var heading = (Paragraph)document.Blocks.FirstBlock;
        var paragraph = (Paragraph)heading.NextBlock;
        var size = Descendants<ComboBox>(host).Single(box => AutomationProperties.GetName(box) == "Text size");
        Check(Descendants<ComboBox>(host).Count() == 2, "Appearance keeps the color scheme and note size pickers");
        var sample = Descendants<TextBlock>(host).Single(block => block.Text == "A note starts here.");
        foreach (var noteSize in new[] { 22, 32 })
        {
            size.SelectedItem = noteSize.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Pump();
            Check(reader.Document == document && editor.FontSize == noteSize && paragraph.FontSize == noteSize &&
                  heading.FontSize == noteSize * 1.4375 && sample.FontSize == noteSize,
                $"Note size {noteSize} updates Edit, the open Read document, and the settings preview");
        }
        Check(!window.UsesDarkAppearance &&
            ((SolidColorBrush)window.FindResource("Paper")).Color == Foldwell.Search.MercuryMaterial.Base(false),
            "Color scheme applies the shared light Mercury surface");
        Shot(window, shots, "15-settings-light-medium", 820, 620);
        Shot(window, shots, "12-settings-light-compact", 390, 650);
        scheme.SelectedItem = "Dark";

        var hex = Descendants<TextBox>(host).Single(box => AutomationProperties.GetName(box) == "Accent color hex");
        var lavender = ((SolidColorBrush)window.FindResource("Accent")).Color;
        var sageButton = Buttons(host).Single(button => AutomationProperties.GetName(button) == "Sage accent");
        Click(sageButton);
        var sage = ((SolidColorBrush)window.FindResource("Accent")).Color;
        Check(sage != lavender && hex.Text == "#9FB8A2" && AutomationProperties.GetItemStatus(sageButton) == "Selected",
            "A swatch updates the accent immediately and exposes its selected state");
        hex.Text = "#774455";
        Check(((SolidColorBrush)window.FindResource("Accent")).Color == sage, "Typing a custom accent keeps the current theme");
        Click(Buttons(host).Single(button => AutomationProperties.GetName(button) == "Apply custom accent"));
        Check(((SolidColorBrush)window.FindResource("Accent")).Color != sage && AutomationProperties.GetItemStatus(sageButton) != "Selected",
            "Apply changes the custom accent");
        var customSidebar = ((SolidColorBrush)window.FindResource("Sidebar")).Color;
        var windowsColor = Buttons(host).Single(button => Equals(button.Content, "Use Windows color"));
        Click(windowsColor);
        Check(AutomationProperties.GetItemStatus(windowsColor) == "Selected" && hex.Text.Length == 0 &&
            ((SolidColorBrush)window.FindResource("Sidebar")).Color != customSidebar,
            "Use Windows color resets the custom accent and window tint");

        var section = Descendants<StackPanel>(host).Single(panel => panel.Children.OfType<TextBlock>()
            .Any(block => AutomationProperties.GetHeadingLevel(block) == AutomationHeadingLevel.Level2));
        Click(Buttons(host).Single(button => Equals(button.Content, "Hotkeys")));
        Pump(35);
        Check(DependencyPropertyHelper.GetValueSource(section, UIElement.OpacityProperty).IsAnimated == SystemParameters.ClientAreaAnimation,
            "Settings fades between sections when Windows enables animations");
        Click(Buttons(host).Single(button => Equals(button.Content, "Appearance")));
        Pump();
        var reduceMotion = Descendants<CheckBox>(host).Single(box => AutomationProperties.GetName(box) == "Reduce motion");
        reduceMotion.IsChecked = true;
        reduceMotion.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, reduceMotion));
        Click(Buttons(host).Single(button => Equals(button.Content, "Hotkeys")));
        Pump();
        Check(Foldwell.Views.Motion.Reduced && !DependencyPropertyHelper.GetValueSource(section, UIElement.OpacityProperty).IsAnimated,
            "Reduce motion skips the settings section transition");
        Check(Buttons(host).Any(button => AutomationProperties.GetName(button) == "Change shortcut for Open graph"),
            "Graph has an editable shortcut and capture is absent");
        Click(Buttons(host).Single(button => Equals(button.Content, "Core plugins")));
        Pump();
        var graph = Descendants<CheckBox>(host).Single(box => AutomationProperties.GetName(box) == "Graph view");
        graph.IsChecked = false;
        graph.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, graph));
        Check(Get<Button>(window, "RibbonGraph").Visibility == Visibility.Collapsed,
            "Core plugin toggle removes graph commands");
        graph.IsChecked = true;
        graph.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, graph));
        Click(Buttons(host).Single(button => Equals(button.Content, "Interface")));
        Pump();
        window.Width = 980;
        Pump();
        var menu = Descendants<CheckBox>(host).Single(box => AutomationProperties.GetName(box) == "Show native menu");
        menu.IsChecked = true;
        menu.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, menu));
        Check(Get<Menu>(window, "DesktopMenu").IsVisible, "Interface toggle enables the File and View menu");
        menu.IsChecked = false;
        menu.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, menu));
        var native = Descendants<ComboBox>(host).Single(box => AutomationProperties.GetName(box) == "Window frame");
        native.SelectedItem = "Windows";
        Check(System.Windows.Shell.WindowChrome.GetWindowChrome(window) is null, "Windows frame preference changes the actual window frame");
        native.SelectedItem = "Mercury";
        var separate = Descendants<CheckBox>(host).Single(box => AutomationProperties.GetName(box) == "Open settings in a new window");
        separate.IsChecked = true;
        separate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, separate));
        Click(Buttons(host).Single(button => AutomationProperties.GetName(button) == "Close settings"));
        Check(workspace.IsVisible && workspace.IsEnabled && reader.IsVisible, "Closing Settings returns to the open note");
        Click(Get<Button>(window, "EditTab"));
        Check(Get<Views.VisualNoteEditor>(window, "VisualBody").IsVisible && editor.FontSize == 32, "Edit opens at the selected size");
        Click(Get<Button>(window, "ReadTab"));
        Check(reader.Document.FontSize == 32, "A newly rendered Read document uses the selected size");
        Click(settings);
        Pump();
        Check(!host.IsVisible && window.OwnedWindows.Count == 1, "Optional settings window opens on the next visit");
        window.OwnedWindows[0].Close();
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T item) yield return item;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static T Get<T>(FrameworkElement root, string name) where T : FrameworkElement =>
        root.FindName(name) as T ?? throw new InvalidOperationException($"Missing control {name}");

    private static IEnumerable<Button> Buttons(DependencyObject root)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is Button button && button.IsVisible)
                yield return button;
            foreach (var nested in Buttons(child))
                yield return nested;
        }
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));

    private static void OpenWorkspaceMenuItem(MainWindow window, string name) =>
        OpenHeaderMenuItem(window, "WorkspaceLocationButton", name);

    private static void OpenHeaderMenuItem(MainWindow window, string buttonName, string name)
    {
        var popup = OpenTestMenu(window, buttonName);
        var item = popup.Items.OfType<MenuItem>().Single(item => Equals(item.Header, name));
        popup.IsOpen = false;
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
        Pump();
    }

    private static IEnumerable<string> FindMenuLabels(MainWindow window, string buttonName)
    {
        var popup = OpenTestMenu(window, buttonName);
        var labels = popup.Items.OfType<MenuItem>().Select(item => (string)item.Header).ToArray();
        popup.IsOpen = false;
        Pump();
        return labels;
    }

    private static ContextMenu OpenTestMenu(MainWindow window, string buttonName)
    {
        Click(Get<Button>(window, buttonName));
        Pump();
        return PresentationSource.CurrentSources.Cast<PresentationSource>()
            .Select(source => source.RootVisual).OfType<FrameworkElement>()
            .SelectMany(root => Descendants<ContextMenu>(root)).Single(menu => menu.IsOpen);
    }

    private static void Pump(int delay = 0)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(Math.Max(5, delay)) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void Shot(MainWindow window, string folder, string name, double width, double height)
    {
        window.Width = width;
        window.Height = height;
        Pump(110);
        window.UpdateLayout();
        var content = (FrameworkElement)window.Content;
        var pixelWidth = (int)Math.Ceiling(content.ActualWidth);
        var pixelHeight = (int)Math.Ceiling(content.ActualHeight);
        var image = new RenderTargetBitmap(pixelWidth, pixelHeight, 96, 96, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var paint = visual.RenderOpen())
        {
            paint.DrawRectangle(window.Background, null, new Rect(0, 0, pixelWidth, pixelHeight));
            var brush = new VisualBrush(content) { ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(0, 0, pixelWidth, pixelHeight), Stretch = Stretch.None };
            paint.DrawRectangle(brush, null, new Rect(0, 0, pixelWidth, pixelHeight));
        }
        image.Render(visual);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using var output = File.Create(Path.Combine(folder, name + ".png"));
        png.Save(output);
        Console.WriteLine($"Screenshot {name} {pixelWidth}×{pixelHeight} client pixels");
    }

    private static void PackagedChecks(string temp, string exe)
    {
        var distribution = Directory.CreateDirectory(Path.Combine(temp, "portable copy")).FullName;
        var copy = Path.Combine(distribution, "Titanium.exe");
        var source = Path.GetDirectoryName(exe)!;
        var sharedRuntime = File.Exists(Path.Combine(source, "Titanium.runtimeconfig.json"));
        if (sharedRuntime)
        {
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var destination = Path.Combine(distribution, Path.GetRelativePath(source, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination);
            }
        }
        else
        {
            File.Copy(exe, copy);
            var layoutDll = Path.Combine(source, "foldwell_layout.dll");
            if (File.Exists(layoutDll)) File.Copy(layoutDll, Path.Combine(distribution, "foldwell_layout.dll"));
        }
        var hasLayout = File.Exists(Path.Combine(distribution, "foldwell_layout.dll"));
        var vault = Path.Combine(temp, "portable vault");
        Process Launch()
        {
            var info = new ProcessStartInfo(copy) { WorkingDirectory = distribution, WindowStyle = ProcessWindowStyle.Hidden };
            info.ArgumentList.Add("--workspace");
            info.ArgumentList.Add(vault);
            info.Environment["DOTNET_ROOT"] = Path.Combine(temp, "missing runtime");
            info.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = Path.Combine(temp, "bundle");
            return Process.Start(info) ?? throw new InvalidOperationException("The standalone executable could not start.");
        }
        using (var process = Launch())
        {
            try
            {
                var app = FindWindow(process);
                Check(WindowFitsWorkArea((IntPtr)app.Current.NativeWindowHandle), "Standalone launch fits the monitor work area");
                Invoke(ById(app, "NewProjectButton"));
                var projectDialog = OwnedWindow(process.Id, "New project");
                var projectName = ByName(projectDialog, "Name", ControlType.Edit, process.Id);
                ((ValuePattern)projectName.GetCurrentPattern(ValuePattern.Pattern)).SetValue("Portable project");
                Invoke(ByName(projectDialog, "Create project", ControlType.Button, process.Id));
                WaitFor(() => Directory.GetFiles(Path.Combine(vault, "projects"), "*.json").Length == 1, "create project through dialog");
                Invoke(ById(app, "QuickNoteButton"));
                var title = ById(app, "TitleBox");
                ((ValuePattern)title.GetCurrentPattern(ValuePattern.Pattern)).SetValue("Portable check");
                OpenMarkdownSource(app, process.Id);
                var body = ById(app, "BodyBox");
                ((ValuePattern)body.GetCurrentPattern(ValuePattern.Pattern)).SetValue("# Offline draft\n\nStandalone check.");
                WaitFor(() => Directory.GetFiles(Path.Combine(vault, "notes"), "*.md").Any(path =>
                    File.ReadAllText(path).Contains("Standalone check.")), "standalone autosave");
                var snapshot = LocalFiles.Read<Project>(Directory.GetFiles(Path.Combine(vault, "projects"), "*.json").Single());
                var noteFile = Directory.GetFiles(Path.Combine(vault, "notes"), "*.md").Single();
                Check(File.ReadAllText(noteFile).Contains(snapshot.Id.ToString()), "Packaged autosave keeps the note in its project");
                if (hasLayout)
                {
                    Invoke(ById(app, "PlanModeButton"));
                    ById(app, "SpatialBoard");
                    ById(app, "PlanPenButton");
                    Check(true, "Portable package opens a Plan Mode copy with the native layout library beside the EXE");
                }
                Check(sharedRuntime ? File.Exists(Path.Combine(distribution, "hostfxr.dll")) :
                    Directory.GetFiles(distribution).Length == (hasLayout ? 2 : 1), "Portable note workflow needs no machine-wide runtime");
                var probe = new ProcessStartInfo("powershell.exe") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
                probe.ArgumentList.Add("-NoProfile");
                probe.ArgumentList.Add("-Command");
                probe.ArgumentList.Add($"@(Get-NetTCPConnection -OwningProcess {process.Id} -ErrorAction SilentlyContinue).Count + @(Get-NetUDPEndpoint -OwningProcess {process.Id} -ErrorAction SilentlyContinue).Count");
                using var sockets = Process.Start(probe) ?? throw new InvalidOperationException("Could not inspect Windows endpoints.");
                var result = sockets.StandardOutput.ReadToEnd().Trim();
                sockets.WaitForExit();
                Check(result == "0", "Packaged process had zero TCP and UDP endpoints during note workflow");
                process.CloseMainWindow();
                Check(process.WaitForExit(5500) && process.ExitCode == 0, "Packaged app closes normally");
            }
            finally { if (!process.HasExited) { process.Kill(); process.WaitForExit(); } }
        }
        using (var process = Launch())
        {
            try
            {
                var app = FindWindow(process);
                var title = new PropertyCondition(AutomationElement.NameProperty, "Portable check");
                AutomationElement? card = null;
                WaitFor(() => (card = app.FindFirst(TreeScope.Descendants, title)) is not null, "saved card after packaged restart", 12000);
                Invoke(card!);
                OpenMarkdownSource(app, process.Id);
                var body = ById(app, "BodyBox");
                Check(((ValuePattern)body.GetCurrentPattern(ValuePattern.Pattern)).Current.Value.Contains("# Offline draft"),
                    "Packaged note reopens with Markdown after process restart");
                var projectPath = Directory.GetFiles(Path.Combine(vault, "projects"), "*.json").Single();
                var project = LocalFiles.Read<Project>(projectPath);
                Check(project.Name == "Portable project" && Directory.GetFiles(Path.Combine(vault, "notes"), "*.md")
                    .All(path => File.ReadAllText(path).Contains(project.Id.ToString())), "Packaged project and note placement survive restart");
                process.CloseMainWindow();
                Check(process.WaitForExit(5500), "Second standalone launch closes");
            }
            finally { if (!process.HasExited) { process.Kill(); process.WaitForExit(); } }
        }
    }

    private static void OpenMarkdownSource(AutomationElement app, int process)
    {
        Invoke(ById(app, "NoteActionsButton"));
        Invoke(ByName(AutomationElement.RootElement, "Markdown source", ControlType.MenuItem, process));
    }

    private static void Invoke(AutomationElement button) =>
        ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke();

    private static AutomationElement ByName(AutomationElement root, string name, ControlType type, int process)
    {
        AutomationElement? result = null;
        var query = new AndCondition(new PropertyCondition(AutomationElement.NameProperty, name),
            new PropertyCondition(AutomationElement.ControlTypeProperty, type),
            new PropertyCondition(AutomationElement.ProcessIdProperty, process));
        WaitFor(() => (result = root.FindFirst(TreeScope.Descendants, query)) is not null, name);
        return result!;
    }

    private static AutomationElement OwnedWindow(int process, string title)
    {
        var match = IntPtr.Zero;
        var titles = new List<string>();
        try
        {
            WaitFor(() =>
            {
                titles.Clear();
                EnumWindows((window, _) =>
                {
                    GetWindowThreadProcessId(window, out var id);
                    if (id != process) return true;
                    var name = new StringBuilder(256);
                    GetWindowText(window, name, name.Capacity);
                    titles.Add(name.ToString());
                    if (name.ToString() != title) return true;
                    match = window;
                    return false;
                }, IntPtr.Zero);
                return match != IntPtr.Zero;
            }, title);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"{title}. Window titles in the test process were [{string.Join(", ", titles)}].", ex);
        }
        return AutomationElement.FromHandle(match);
    }

    private delegate bool WindowCallback(IntPtr window, IntPtr data);
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public WindowRect Monitor, Work; public uint Flags; }

    private static bool WindowFitsWorkArea(IntPtr hwnd)
    {
        var monitor = MonitorFromWindow(hwnd, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info) || !GetWindowRect(hwnd, out var bounds)) return false;
        Console.WriteLine($"Launch bounds {bounds.Left},{bounds.Top}–{bounds.Right},{bounds.Bottom}. " +
            $"Work area {info.Work.Left},{info.Work.Top}–{info.Work.Right},{info.Work.Bottom}.");
        return bounds.Left >= info.Work.Left && bounds.Top >= info.Work.Top &&
               bounds.Right <= info.Work.Right && bounds.Bottom <= info.Work.Bottom;
    }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out WindowRect rect);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder title, int length);

    private static AutomationElement FindWindow(Process process)
    {
        WaitFor(() =>
        {
            process.Refresh();
            if (process.HasExited) throw new InvalidOperationException($"Titanium exited with {process.ExitCode}.");
            return process.MainWindowHandle != IntPtr.Zero;
        }, "main native window", 16000);
        return AutomationElement.FromHandle(process.MainWindowHandle);
    }

    private static AutomationElement ById(AutomationElement parent, string id)
    {
        AutomationElement? match = null;
        var property = new AndCondition(new PropertyCondition(AutomationElement.AutomationIdProperty, id),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false));
        WaitFor(() => (match = parent.FindFirst(TreeScope.Descendants, property)) is not null, id);
        return match!;
    }
}
