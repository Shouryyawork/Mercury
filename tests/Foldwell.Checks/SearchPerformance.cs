using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using System.Windows.Media;
using Foldwell.Search;
using Foldwell.Storage;

namespace Foldwell.Checks;

internal static partial class Program
{
    private static void DesktopResources(string temp, string exe)
    {
        var root = Path.Combine(temp, "resource-fixture");
        using (var workspace = new Workspace(root))
        {
            var project = workspace.SaveProject(new Project(Guid.NewGuid(), "Window performance", "", "stone", false));
            workspace.CreateNote("Window performance sample", "The note contains a small amount of fixture text.", project.Id, null);
        }
        using var desktop = Process.Start(new ProcessStartInfo(Path.GetFullPath(exe))
            { UseShellExecute = false, ArgumentList = { "--workspace", root } })
            ?? throw new InvalidOperationException("Could not start isolated Desktop.");
        try
        {
            var window = FindWindow(desktop);
            Sample("Desktop library idle");
            Invoke(ByName(window, "Window performance sample", ControlType.Button, desktop.Id));
            _ = ById(window, "TitleBox");
            Sample("Desktop note open");
        }
        finally
        {
            if (!desktop.HasExited)
            {
                desktop.CloseMainWindow();
                if (!desktop.WaitForExit(5000)) { desktop.Kill(); desktop.WaitForExit(); }
            }
        }

        void Sample(string name)
        {
            Thread.Sleep(1000);
            desktop.Refresh();
            var before = desktop.TotalProcessorTime;
            Thread.Sleep(2500);
            desktop.Refresh();
            Console.WriteLine($"METRIC {name} · {ProcessResources.Memory(desktop)} · CPU {(desktop.TotalProcessorTime - before).TotalMilliseconds:F1} ms over 2.5 s");
        }
    }

    private static void SearchActivationOnly(string temp, string exe)
    {
        var root = Path.Combine(temp, "activation");
        var suffix = TitaniumPaths.InstanceSuffix(root);
        var profile = new SearchProfile(TitaniumPaths.SearchSettings(root));
        profile.Update(options => options with { Shortcut = "Ctrl+Alt+F9" });
        using var resident = Process.Start(new ProcessStartInfo(Path.GetFullPath(exe))
            { UseShellExecute = false, ArgumentList = { "--workspace", root, "--launcher", "--qa-screen" } })
            ?? throw new InvalidOperationException("Could not start isolated Search.");
        var title = FileVersionInfo.GetVersionInfo(exe).ProductName == "Mercury" ? "Mercury Search" : "Titanium Search";
        try
        {
            WaitFor(() => WindowNamed(resident.Id, "Titanium.Search.Activation.9CA530D3." + suffix, false) != 0, "Search registers its activation listener");
            Thread.Sleep(1400);
            var before = resident.TotalProcessorTime;
            Thread.Sleep(2500);
            resident.Refresh();
            Console.WriteLine($"METRIC settled resident {ProcessResources.Memory(resident)} · CPU {(resident.TotalProcessorTime - before).TotalMilliseconds:F1} ms over 2.5 s");
            var samples = new List<double>();
            for (var i = 0; i < 10; i++)
            {
                var clock = Stopwatch.StartNew();
                if (!LauncherActivation.Forward(suffix, Activation.Search)) throw new InvalidOperationException("Search activation delivery failed.");
                nint window = 0;
                while (clock.ElapsedMilliseconds < 7000 && (window = WindowNamed(resident.Id, title)) == 0) Thread.Sleep(5);
                if (window == 0) throw new TimeoutException("Search did not become visible.");
                var visible = clock.Elapsed.TotalMilliseconds;
                samples.Add(visible);
                if (i == 0)
                {
                    Thread.Sleep(450);
                    resident.Refresh();
                    Console.WriteLine($"METRIC Search active {ProcessResources.Memory(resident)}");
                }
                Console.WriteLine($"METRIC {(i == 0 ? "first" : "warm")} Search message to visible window {visible:F2} ms");
                if (!LauncherActivation.Forward(suffix, Activation.Search)) throw new InvalidOperationException("Search dismissal delivery failed.");
                WaitFor(() => !IsWindowVisible(window), "Search hides after activation toggle");
                Thread.Sleep(160);
            }
            var warm = samples.Skip(1).Order().ToArray();
            Console.WriteLine($"METRIC warm visibility median {warm[warm.Length / 2]:F2} ms");
            Console.WriteLine($"METRIC warm visibility maximum {warm[^1]:F2} ms");
            Check(samples.Count == 10, "Search opens and dismisses without invoking an AI operation");
        }
        finally { if (!resident.HasExited) { resident.Kill(); resident.WaitForExit(); } }
    }

    private static void SearchActivationPopup(string temp, string exe, bool baseline)
    {
        var root = Path.Combine(temp, "popup");
        var suffix = TitaniumPaths.InstanceSuffix(root);
        new SearchProfile(TitaniumPaths.SearchSettings(root)).Update(options => options with { Shortcut = "Ctrl+Alt+F9" });
        using var resident = Process.Start(new ProcessStartInfo(Path.GetFullPath(exe))
            { UseShellExecute = false, ArgumentList = { "--workspace", root, "--launcher", "--qa-screen" } })
            ?? throw new IOException("Could not start isolated Search.");
        var fixture = new Window { Title = "Activation fixture", Width = 380, Height = 160, Left = 70, Top = 100, Topmost = true };
        GetCursorPos(out var previous);
        try
        {
            fixture.Show();
            var foreground = new WindowInteropHelper(fixture).Handle;
            GetWindowRect(foreground, out var fixtureBounds);
            SetCursorPos(fixtureBounds.Left + 100, fixtureBounds.Top + 80);
            mouse_event(2, 0, 0, 0, 0);
            mouse_event(4, 0, 0, 0, 0);
            Pump(150);
            WaitFor(() => WindowNamed(resident.Id, "Titanium.Search.Activation.9CA530D3." + suffix, false) != 0,
                "Search registers its activation listener");
            Hotkey();
            nint hwnd = 0;
            WaitFor(() => (hwnd = WindowNamed(resident.Id, "Mercury Search")) != 0, "Search opens");
            var window = AutomationElement.FromHandle(hwnd);
            var close = ByName(window, "Close Mercury Search", ControlType.Button, resident.Id);
            var bounds = close.Current.BoundingRectangle;
            Hotkey();
            WaitFor(() => !IsWindowVisible(hwnd), "Search dismisses");
            SetCursorPos((int)(bounds.Left + bounds.Width / 2), (int)(bounds.Top + bounds.Height / 2));
            Hotkey();
            WaitFor(() => IsWindowVisible(hwnd), "Search opens under a stationary pointer");
            var input = ById(AutomationElement.FromHandle(hwnd), "Input");
            WaitFor(() => input.Current.HasKeyboardFocus, "Search opens with keyboard focus");
            SetCursorPos((int)(bounds.Left + bounds.Width / 2) + 1, (int)(bounds.Top + bounds.Height / 2));
            var found = false;
            for (var i = 0; i < 20; i++)
            {
                Pump(75);
                EnumWindows((candidate, _) =>
                {
                    GetWindowThreadProcessId(candidate, out var id);
                    if (candidate == hwnd || id != resident.Id || !IsWindowVisible(candidate)) return true;
                    var popup = AutomationElement.FromHandle(candidate);
                    var detail = popup.FindFirst(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.NameProperty, "Close Search (Esc)"));
                    found |= detail is not null || popup.Current.Name == "Close Search (Esc)";
                    return !found;
                }, 0);
                if (found) break;
            }
            Check(found == baseline, baseline ? "Original Search displays Close Search (Esc) when activated under the pointer" :
                "Search opens under the same pointer without the shortcut tooltip");
        }
        finally
        {
            SetCursorPos(previous.X, previous.Y);
            if (!resident.HasExited) { resident.Kill(); resident.WaitForExit(); }
            fixture.Close();
        }

        static void Hotkey()
        {
            keybd_event(0x11, 0, 0, 0); keybd_event(0x12, 0, 0, 0); keybd_event(0x78, 0, 0, 0);
            keybd_event(0x78, 0, 2, 0); keybd_event(0x12, 0, 2, 0); keybd_event(0x11, 0, 2, 0);
        }
    }

    private static void SearchPerformance(string temp, string exe, string variant, string output)
    {
        var baseline = variant == "baseline";
        var opticsOnly = variant == "optics";
        var clipboardOnly = variant == "clipboard";
        Directory.CreateDirectory(output);
        Environment.SetEnvironmentVariable("TITANIUM_QA_SHOTS", output);
        var root = Path.Combine(temp, "vault");
        var folder = TitaniumPaths.SearchSettings(root);
        var profile = new SearchProfile(folder);
        profile.Update(o => o with { Shortcut = "Ctrl+Alt+F9" });
        var notes = Process.GetProcessesByName("Titanium").Select(process => process.Id).ToHashSet();
        var existingListeners = Process.GetProcessesByName("Titanium.Launcher").Select(process => process.Id).ToHashSet();
        var backdrop = new Window
        {
            Title = "Titanium performance fixture", WindowStyle = WindowStyle.None, WindowState = WindowState.Maximized,
            Topmost = true, ShowInTaskbar = false, Background = Brushes.Gray, Content = new System.Windows.Controls.Grid()
        };
        var children = new HashSet<int>();
        var windowTitle = FileVersionInfo.GetVersionInfo(exe).ProductName == "Mercury" ? "Mercury Search" : "Titanium Search";
        var activation = "Titanium.Search.Activation.9CA530D3." + TitaniumPaths.InstanceSuffix(root);
        var watch = Stopwatch.StartNew();
        Process Start(string mode)
        {
            watch.Restart();
            var process = Process.Start(new ProcessStartInfo(Path.GetFullPath(exe))
                { UseShellExecute = false, ArgumentList = { "--workspace", root, mode, "--qa-screen" } })!;
            children.Add(process.Id);
            return process;
        }
        void Hotkey()
        {
            keybd_event(0x11, 0, 0, 0); keybd_event(0x12, 0, 0, 0); keybd_event(0x78, 0, 0, 0);
            keybd_event(0x78, 0, 2, 0); keybd_event(0x12, 0, 2, 0); keybd_event(0x11, 0, 2, 0);
        }
        void Tap(byte key, nint target)
        {
            if (GetForegroundWindow() != target) throw new InvalidOperationException("Search lacks foreground input.");
            keybd_event(key, 0, 0, 0); keybd_event(key, 0, 2, 0);
        }
        static void PromptMetric(string sample, double hwndTime, double focusTime) =>
            Console.WriteLine($"METRIC {sample}: visible HWND {hwndTime:F2} ms · UI Automation focus {focusTime:F2} ms");
        (nint Window, AutomationElement Input, double Visible, double Focus) Observe(int pid)
        {
            nint window = 0;
            WaitFor(() => (window = WindowNamed(pid, windowTitle)) != 0, "Search becomes visible");
            var visible = watch.Elapsed.TotalMilliseconds;
            var input = ById(AutomationElement.FromHandle(window), "Input");
            WaitFor(() => input.Current.HasKeyboardFocus, "Search receives input focus");
            return (window, input, visible, watch.Elapsed.TotalMilliseconds);
        }
        void MeasureIdle(Process process, string name)
        {
            process.Refresh();
            var cpu = process.TotalProcessorTime;
            var time = Stopwatch.StartNew();
            Pump(2500);
            process.Refresh();
            Console.WriteLine($"METRIC {name}: {ProcessResources.Memory(process)} · CPU {(process.TotalProcessorTime - cpu).TotalMilliseconds:F1} ms in {time.Elapsed.TotalSeconds:F2} s");
        }
        backdrop.Show();
        GetCursorPos(out var initialPointer);
        try
        {
            var backgroundHwnd = new WindowInteropHelper(backdrop).Handle;
            GetWindowRect(backgroundHwnd, out var backgroundBounds);
            SetCursorPos(backgroundBounds.Left + 120, backgroundBounds.Top + 100);
            if (WindowFromPoint(new CursorPoint { X = backgroundBounds.Left + 120, Y = backgroundBounds.Top + 100 }) == backgroundHwnd)
            { mouse_event(2, 0, 0, 0, 0); mouse_event(4, 0, 0, 0, 0); }
            Pump(150);
            for (var i = 0; i < (opticsOnly || clipboardOnly ? 0 : 3); i++)
            {
                using var process = Start("--search");
                var cold = Observe(process.Id);
                PromptMetric("cold process launch", cold.Visible, cold.Focus);
                Tap(0x1b, cold.Window);
                WaitFor(() => !IsWindowVisible(cold.Window), "Escape hides Search");
                process.Kill();
                process.WaitForExit();
                Pump(150);
            }

            using var resident = Start("--launcher");
            WaitFor(() => WindowNamed(resident.Id, activation, false) != 0, "hidden activation listener");
            Console.WriteLine($"METRIC process to activation listener {watch.Elapsed.TotalMilliseconds:F2} ms");
            Pump(1300);
            Check(WindowNamed(resident.Id, windowTitle) == 0, "Startup leaves the Search window invisible");
            for (var i = 0; i < 8; i++)
            {
                watch.Restart();
                Hotkey();
                var sample = Observe(resident.Id);
                PromptMetric(i == 0 ? "first resident hotkey" : "resident hotkey", sample.Visible, sample.Focus);
                if (i == 0)
                {
                    var window = AutomationElement.FromHandle(sample.Window);
                    if (clipboardOnly)
                    {
                        watch.Restart();
                        Tap(0x72, sample.Window);
                        AutomationElement? clipboardList = null;
                        var clipboardId = new PropertyCondition(AutomationElement.AutomationIdProperty, "Results");
                        WaitFor(() => (clipboardList = window.FindFirst(TreeScope.Descendants, clipboardId)) is { } list && !list.Current.IsOffscreen,
                            "Clipboard has populated history");
                        Console.WriteLine($"METRIC Clipboard load to visible list {watch.Elapsed.TotalMilliseconds:F2} ms");
                        var scroll = (ScrollPattern)clipboardList!.GetCurrentPattern(ScrollPattern.Pattern);
                        Check(scroll.Current.VerticallyScrollable, "Clipboard history fills the viewport");
                        var rect = clipboardList.Current.BoundingRectangle;
                        var x = (int)(rect.Left + rect.Width / 2);
                        var y = (int)(rect.Top + rect.Height / 2);
                        SetCursorPos(x, y);
                        Pump(140);
                        var movement = 0;
                        for (var wheel = 0; wheel < 24; wheel++)
                        {
                            var previous = scroll.Current.VerticalScrollPercent;
                            var delta = previous >= 50 ? 120 : -120;
                            PostMessage(sample.Window, 0x020A, delta << 16, (x & 65535) | (y << 16));
                            Pump(160);
                            if (scroll.Current.VerticalScrollPercent != previous) movement++;
                        }
                        Console.WriteLine($"METRIC Clipboard wheel inputs that moved the viewport {movement}/24");
                        Check(movement == 24, "All repeated Clipboard wheel inputs moved the viewport");
                        Tap(0x1b, sample.Window);
                        WaitFor(() => !IsWindowVisible(sample.Window), "Escape hides Clipboard");
                        Pump(200);
                        return;
                    }
                    var value = (ValuePattern)sample.Input.GetCurrentPattern(ValuePattern.Pattern);
                    Pump(450);
                    var inputBounds = sample.Input.Current.BoundingRectangle;
                    var lensX = (int)(inputBounds.Left + inputBounds.Width / 2);
                    var lensY = (int)(inputBounds.Top + inputBounds.Height * .82);
                    foreach (var color in new[] { "#777777", "#F5F5F5", "#37B154", "#D14736", "#8B54BD" })
                    {
                        backdrop.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
                        Pump(650);
                        FreezeLens(sample.Window, true);
                        var dc = GetDC(0);
                        var pixel = GetPixel(dc, lensX, lensY);
                        ReleaseDC(0, dc);
                        var (r, g, b) = (pixel & 255, (pixel >> 8) & 255, (pixel >> 16) & 255);
                        if (opticsOnly) Check(color switch
                        {
                            "#37B154" => g > r + 4 && g > b + 4,
                            "#D14736" => r > g + 4 && r > b + 4,
                            "#8B54BD" => b > g + 4 && r > g + 4,
                            _ => Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) <= 2
                        }, $"Glass over {color} has the expected hue (sample RGB {r},{g},{b})");
                        OverlayShot(sample.Window, $"glass-{color[1..]}", 8);
                        FreezeLens(sample.Window, false);
                    }
                    backdrop.Background = QaBackground(false);
                    Pump(180);
                    FreezeLens(sample.Window, true);
                    OverlayShot(sample.Window, "glass-over-gradient-window", 8);
                    FreezeLens(sample.Window, false);
                    var wallpapers = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Web", "Wallpaper");
                    if (Directory.Exists(wallpapers))
                    {
                        var files = Directory.EnumerateFiles(wallpapers, "*.jpg", SearchOption.AllDirectories).Take(2).ToArray();
                        for (var index = 0; index < files.Length; index++)
                        {
                            backdrop.Background = new ImageBrush(new System.Windows.Media.Imaging.BitmapImage(new Uri(files[index])))
                                { Stretch = Stretch.UniformToFill };
                            Pump(220);
                            FreezeLens(sample.Window, true);
                            OverlayShot(sample.Window, $"glass-over-windows-wallpaper-{index + 1}", 8);
                            FreezeLens(sample.Window, false);
                        }
                    }
                    if (opticsOnly) return;
                    var target = new PropertyCondition(AutomationElement.NameProperty, "Gmail");
                    watch.Restart();
                    value.SetValue("mail");
                    WaitFor(() => window.FindFirst(TreeScope.Descendants, target) is not null, "mail finds Gmail");
                    Console.WriteLine($"METRIC mail UI result {watch.Elapsed.TotalMilliseconds:F2} ms");
                    void Scroll(string id, string name)
                    {
                        var list = window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id));
                        if (list?.GetCurrentPattern(ScrollPattern.Pattern) is not ScrollPattern scroll || !scroll.Current.VerticallyScrollable)
                        { Console.WriteLine($"METRIC {name} scrolling unavailable: viewport is not filled"); return; }
                        var rect = list.Current.BoundingRectangle;
                        SetCursorPos((int)(rect.Left + rect.Width / 2), (int)(rect.Top + rect.Height / 2));
                        Pump(90);
                        var before = scroll.Current.VerticalScrollPercent;
                        if (before > 0) { scroll.SetScrollPercent(-1, 0); Pump(120); }
                        watch.Restart();
                        var position = ((int)rect.Left + (int)rect.Width / 2) | (((int)rect.Top + (int)rect.Height / 2) << 16);
                        PostMessage(sample.Window, 0x020A, unchecked((nint)(-120 << 16)), position);
                        try
                        {
                            WaitFor(() => scroll.Current.VerticalScrollPercent > 0, name + " wheel scrolls", 1200);
                            Console.WriteLine($"METRIC {name} wheel to changed UIA scroll offset {watch.Elapsed.TotalMilliseconds:F2} ms");
                        }
                        catch (TimeoutException) { Console.WriteLine($"METRIC {name} wheel did not change the reported offset"); }
                        Pump(330);
                    }
                    value.SetValue("a");
                    Pump(400);
                    Scroll("Results", "universal");
                    Tap(0x70, sample.Window);
                    value.SetValue("");
                    Pump(300);
                    Scroll("Apps", "Applications");
                    Tap(0x71, sample.Window);
                    Pump(450);
                    Scroll("Results", "Files");
                    watch.Restart();
                    Tap(0x72, sample.Window);
                    var status = new PropertyCondition(AutomationElement.AutomationIdProperty, "ResultStatus");
                    var listId = new PropertyCondition(AutomationElement.AutomationIdProperty, "Results");
                    bool populated = false;
                    WaitFor(() => (populated = window.FindFirst(TreeScope.Descendants, listId) is { } list && !list.Current.IsOffscreen) ||
                        window.FindFirst(TreeScope.Descendants, status) is { } label && !label.Current.IsOffscreen &&
                        !label.Current.Name.StartsWith("Loading", StringComparison.Ordinal), "Clipboard mode is loaded");
                    Console.WriteLine($"METRIC clipboard UI load {watch.Elapsed.TotalMilliseconds:F2} ms · {(populated ? "history present" : "empty, disabled or unavailable")}");
                    if (populated) Scroll("Results", "Clipboard");
                    Console.WriteLine("METRIC active GPU · " + SearchSettingsWindow.SampleGpu(resident.Id));
                }
                Tap(0x1b, sample.Window);
                WaitFor(() => !IsWindowVisible(sample.Window), "Escape hides resident Search");
                Pump(180);
            }
            MeasureIdle(resident, "hidden resident");
            Console.WriteLine("METRIC hidden GPU · " + SearchSettingsWindow.SampleGpu(resident.Id));
            if (baseline)
            {
                WaitFor(() => resident.HasExited, "baseline retires to native standby", 38000);
                var native = Process.GetProcessesByName("Titanium.Launcher").SingleOrDefault(process => !existingListeners.Contains(process.Id));
                if (native is not null) { children.Add(native.Id); MeasureIdle(native, "native standby"); }
                watch.Restart();
                Hotkey();
                var newPid = 0;
                WaitFor(() => (newPid = Process.GetProcessesByName("Titanium.Search").Select(process => process.Id)
                    .FirstOrDefault(pid => WindowNamed(pid, activation, false) != 0)) != 0, "native standby spawns Search");
                children.Add(newPid);
                var sample = Observe(newPid);
                PromptMetric("native standby hotkey", sample.Visible, sample.Focus);
                if (GetForegroundWindow() == sample.Window) Tap(0x1b, sample.Window);
                Pump(300);
            }
            else
            {
                Pump(31000);
                Check(!resident.HasExited && WindowNamed(resident.Id, windowTitle) == 0, "Search stays resident and hidden beyond the former timeout");
            }
            Check(Process.GetProcessesByName("Titanium").All(process => notes.Contains(process.Id)), "Search performance run starts no Notes process");
        }
        finally
        {
            SetCursorPos(initialPointer.X, initialPointer.Y);
            backdrop.Close();
            if (File.Exists(Path.Combine(folder, "titanium-diagnostics.jsonl")))
                File.Copy(Path.Combine(folder, "titanium-diagnostics.jsonl"), Path.Combine(output, "diagnostics.jsonl"), true);
            foreach (var pid in children)
            {
                try { using var process = Process.GetProcessById(pid); if (!process.HasExited) { process.Kill(); process.WaitForExit(); } }
                catch (ArgumentException) { }
            }
        }
    }
}
