using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using Foldwell.Search;
using Foldwell.Storage;

namespace Foldwell.Checks;

internal static partial class Program
{
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint from, uint to, bool attach);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern void keybd_event(byte vk, byte scan, uint flags, nuint extra);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint PostMessage(nint hwnd, uint message, nint w, nint l);

    [DllImport("user32.dll")] private static extern nint WindowFromPoint(CursorPoint pt);
    [DllImport("user32.dll")] private static extern nint SendMessageTimeout(nint hwnd, uint message, nint wParam, nint lParam, uint flags, uint timeout, out nint result);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out CursorPoint pos);
    [StructLayout(LayoutKind.Sequential)] private struct CursorPoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint x, uint y, uint data, nuint extra);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("gdi32.dll")] private static extern uint GetPixel(nint dc, int x, int y);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint source);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleBitmap(nint dc, int width, int height);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint dst, int x, int y, int w, int h, nint src, int sx, int sy, uint op);

    private static void OverlayShot(nint handle, string name, int padding = 26)
    {
        if (Environment.GetEnvironmentVariable("TITANIUM_QA_SHOTS") is not { } folder) return;
        Directory.CreateDirectory(folder);
        GetWindowRect(handle, out var bounds);
        var width = bounds.Right - bounds.Left + 2 * padding;
        var height = bounds.Bottom - bounds.Top + 2 * padding;
        var dc = GetDC(0);
        var destination = CreateCompatibleDC(dc);
        var bitmap = CreateCompatibleBitmap(dc,width,height);
        var previous = SelectObject(destination, bitmap);
        try
        {
            if (!BitBlt(destination, 0, 0, width, height, dc, bounds.Left - padding, bounds.Top - padding, 0x40CC0020))
                throw new IOException("Composited desktop screenshot failed.");
            var image = System.Windows.Interop.Imaging.CreateBitmapSourceFromHBitmap(bitmap,0,System.Windows.Int32Rect.Empty,
                System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
            var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
            png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
            using var file = File.Create(Path.Combine(folder,name + ".png"));
            png.Save(file);
        }
        finally { SelectObject(destination,previous); DeleteObject(bitmap); DeleteDC(destination); ReleaseDC(0,dc); }
    }

    private static void FreezeLens(nint hwnd, bool freeze)
    {
        if (SendMessageTimeout(hwnd, 0x8011, freeze ? 1 : 0, 0, 2, 1500, out var result) == 0 || result == 0)
            throw new InvalidOperationException("The isolated Search process did not expose its glass frame for QA.");
        Pump(100);
    }

    private static nint WindowNamed(int pid, string title, bool visible = true)
    {
        nint found = 0;
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var owner);
            if (owner != pid || (visible && !IsWindowVisible(hwnd))) return true;
            var text = new StringBuilder(256);
            GetWindowText(hwnd, text, text.Capacity);
            if (text.ToString() != title) return true;
            found = hwnd;
            return false;
        }, 0);
        return found;
    }

    private static System.Windows.Media.Brush QaBackground(bool warm)
    {
        var stops = warm ? new[] { "#DDD5BF", "#C5A683", "#D8B071", "#53464C" } :
            new[] { "#526580", "#A6BCC9", "#6484A0", "#222C42" };
        var brush = new System.Windows.Media.LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(.9, 1) };
        for (int i = 0; i < stops.Length; i++)
            brush.GradientStops.Add(new((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(stops[i]),
                i / (double)(stops.Length - 1)));
        return brush;
    }

    private static void LauncherChecks(string temp, string exe)
    {
        var root = Path.Combine(temp, "vault");
        var profile = new SearchProfile(root + ".titanium-test");
        profile.Update(o => o with { Shortcut = "Ctrl+Alt+F9", Position = null });
        var workspaceBefore = Process.GetProcessesByName("Titanium").Select(process => process.Id).ToHashSet();
        var watch = Stopwatch.StartNew();
        using var p = Process.Start(new ProcessStartInfo(Path.GetFullPath(exe))
            { UseShellExecute = false, ArgumentList = { "--workspace", root, "--launcher", "--qa-screen" } })!;
        try
        {
            var suffix = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant())))[..16];
            var activationTitle = "Titanium.Search.Activation.9CA530D3." + suffix;
            WaitFor(() => WindowNamed(p.Id, activationTitle, false) != 0, "launcher initialized");
            Console.WriteLine($"METRIC process to hidden activation HWND {watch.Elapsed.TotalMilliseconds:F1} ms");
            Thread.Sleep(350);
            Check(WindowNamed(p.Id, "Titanium Search") == 0 && Process.GetProcessesByName("Titanium").All(process => workspaceBefore.Contains(process.Id)), "Hidden Search starts no Workspace process");
            p.Refresh();
            var before = p.TotalProcessorTime;
            var idle = Stopwatch.StartNew();
            Thread.Sleep(2000);
            p.Refresh();
            Console.WriteLine($"METRIC pre-use launcher working set={p.WorkingSet64 / 1048576.0:F1} MiB · idle CPU {(p.TotalProcessorTime - before).TotalMilliseconds:F1} ms over {idle.Elapsed.TotalSeconds:F2} s");
            void Hotkey()
            {
                keybd_event(0x11,0,0,0); keybd_event(0x12,0,0,0); keybd_event(0x78,0,0,0);
                keybd_event(0x78,0,2,0); keybd_event(0x12,0,2,0); keybd_event(0x11,0,2,0);
            }
            nint Show()
            {
                Hotkey();
                nint handle = 0;
                WaitFor(() => (handle = WindowNamed(p.Id,"Titanium Search")) != 0, "hotkey opens Search");
                return handle;
            }
            void Tap(byte key, nint target)
            {
                if (GetForegroundWindow() != target) throw new InvalidOperationException("Search lost foreground focus.");
                keybd_event(key,0,0,0); keybd_event(key,0,2,0);
            }
            var backdrop = new System.Windows.Window
            {
                Title = "Titanium QA background", WindowStyle = System.Windows.WindowStyle.None,
                WindowState = System.Windows.WindowState.Maximized, Topmost = true, ShowInTaskbar = false, Background = QaBackground(false),
                Content = new System.Windows.Controls.TextBlock { Text = "Live desktop surface", FontSize = 22,
                    Foreground = System.Windows.Media.Brushes.White, Margin = new System.Windows.Thickness(46) }
            };
            backdrop.Show();
            Pump(200);
            var backdropHandle = new System.Windows.Interop.WindowInteropHelper(backdrop).Handle;
            SetWindowPos(backdropHandle, -1, 0, 0, 0, 0, 0x43);
            GetWindowRect(backdropHandle, out var backdropBounds);
            GetCursorPos(out var initialPointer);
            SetCursorPos(backdropBounds.Left + 120, backdropBounds.Top + 100);
            Check(WindowFromPoint(new CursorPoint { X = backdropBounds.Left + 120, Y = backdropBounds.Top + 100 }) == backdropHandle,
                "QA background owns its foreground click point");
            mouse_event(2, 0, 0, 0, 0);
            mouse_event(4, 0, 0, 0, 0);
            Pump(120);
            SetCursorPos(initialPointer.X, initialPointer.Y);
            if (GetForegroundWindow() != backdropHandle)
            {
                var foregroundThread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
                var thread = GetCurrentThreadId();
                if (foregroundThread != 0 && foregroundThread != thread && AttachThreadInput(thread, foregroundThread, true))
                {
                    try { SetForegroundWindow(backdropHandle); }
                    finally { AttachThreadInput(thread, foregroundThread, false); }
                }
            }
            WaitFor(() => GetForegroundWindow() == backdropHandle, "QA background is active before Search");
            var handle = Show();
            Check(WindowFitsWorkArea(handle), "Search fits the monitor work area");
            var window = AutomationElement.FromHandle(handle);
            var input = ById(window, "Input");
            WaitFor(() => input.Current.HasKeyboardFocus, "automatic keyboard focus");
            Check(Process.GetProcessesByName("Titanium").All(process => workspaceBefore.Contains(process.Id)),
                "Registered hotkey focuses Search while Workspace stays closed");
            GetWindowRect(handle, out var bounds);
            var backdropWidth = backdropBounds.Right - backdropBounds.Left;
            var backdropHeight = backdropBounds.Bottom - backdropBounds.Top;
            var inputBounds = input.Current.BoundingRectangle;
            Check(Math.Abs((bounds.Left + bounds.Right) - (backdropBounds.Left + backdropBounds.Right)) < 24 &&
                bounds.Top < backdropBounds.Top + backdropHeight / 5 && inputBounds.Width < backdropWidth / 2,
                "Compact Search starts horizontally centered in the upper work area");
            var sampleX = (int)(inputBounds.Left + inputBounds.Width / 2);
            var sampleY = (int)(inputBounds.Top + inputBounds.Height * .82);
            uint Sample(int x, int y)
            {
                var dc = GetDC(0);
                try { return GetPixel(dc, x, y); }
                finally { ReleaseDC(0, dc); }
            }
            Pump(450);
            Check(WindowFromPoint(new CursorPoint { X = sampleX, Y = sampleY }) == handle &&
                GetForegroundWindow() == handle, "Search owns the foreground over another application");
            FreezeLens(handle, true);
            var cool = Sample(sampleX, sampleY);
            var coolCorner = Sample(bounds.Left + 2, bounds.Top + 2);
            if (WindowFromPoint(new CursorPoint { X = bounds.Left + 2, Y = bounds.Top + 2 }) == backdropHandle) OverlayShot(handle, "glass-over-cool");
            FreezeLens(handle, false);
            backdrop.Background = QaBackground(true);
            Pump(500);
            var rawWarm = Sample(sampleX, sampleY);
            FreezeLens(handle, true);
            var warm = Sample(sampleX, sampleY);
            if (WindowFromPoint(new CursorPoint { X = bounds.Left + 2, Y = bounds.Top + 2 }) == backdropHandle) OverlayShot(handle, "glass-over-warm");
            FreezeLens(handle, false);
            Console.WriteLine($"MATERIAL pixel cool={cool:X6} warm={warm:X6}; {coolCorner:X6} in transparent corner");
            if (!System.Windows.SystemParameters.HighContrast)
                Check(cool != warm && warm != rawWarm, "Live glass changes the rendered interior pixel as the background changes");
            Check(WindowFromPoint(new CursorPoint { X = bounds.Left + 2, Y = bounds.Top + 2 }) == backdropHandle,
                "Transparent outer corner exposes the underlying window");
            Tap(0x1B, handle);
            Pump(220);
            Console.WriteLine($"FOCUS Escape foreground={GetForegroundWindow():X} expected={backdropHandle:X} visible={IsWindowVisible(handle)}");
            WaitFor(() => !IsWindowVisible(handle) && GetForegroundWindow() == backdropHandle, "Escape restores the previous foreground");
            Check(true, "Escape dismisses Search and restores the previous foreground");
            handle = Show();
            Tap(0x4B, handle);
            var value = (ValuePattern)input.GetCurrentPattern(ValuePattern.Pattern);
            WaitFor(() => value.Current.Value.Equals("k", StringComparison.OrdinalIgnoreCase),
                "typing goes to the search field without clicking it");
            Check(true, "Search accepts real typing immediately after opening");
            Tap(0x08, handle);
            GetCursorPos(out var original);
            try
            {
                inputBounds = input.Current.BoundingRectangle;
                var gripX = (int)(inputBounds.Right + inputBounds.Height * .45);
                var gripY = (int)(inputBounds.Top + inputBounds.Height / 2);
                SetCursorPos(gripX, gripY);
                mouse_event(2, 0, 0, 0, 0);
                Thread.Sleep(100);
                SetCursorPos(gripX + 80, gripY + 50);
                Thread.Sleep(160);
                mouse_event(4, 0, 0, 0, 0);
                WaitFor(() => new SearchProfile(root + ".titanium-test").Options.Position is { } saved &&
                    saved.X >= bounds.Left + 30, "drag saved");
                Check(true, "Dragging the Titanium grip saves Search position");
                SetCursorPos(bounds.Left - 36, bounds.Top + 28);
                mouse_event(2, 0, 0, 0, 0);
                mouse_event(4, 0, 0, 0, 0);
                Pump(220);
                WaitFor(() => !IsWindowVisible(handle) && GetForegroundWindow() == backdropHandle, "outside click dismisses");
                Check(true, "Clicking outside dismisses Search and gives focus to the clicked window");
            }
            finally { mouse_event(4, 0, 0, 0, 0); SetCursorPos(original.X, original.Y); }
            handle = Show();
            GetWindowRect(handle, out var positioned);
            Check(positioned.Left >= bounds.Left + 30, "Search restores dragged coordinates");
            Console.WriteLine("METRIC visible GPU · " + SearchSettingsWindow.SampleGpu(p.Id));
            void SetQuery(string text, bool expectResults = true)
            {
                ((ValuePattern)input.GetCurrentPattern(ValuePattern.Pattern)).SetValue(text);
                if (expectResults) ById(window, "Results");
            }
            SetQuery("create project Titanium QA");
            Thread.Sleep(250);
            FreezeLens(handle, true);
            OverlayShot(handle, "search-command", 0);
            FreezeLens(handle, false);
            Check(!Directory.Exists(Path.Combine(root,"projects")), "Typing a command does not create a workspace or project");
            Tap(13, handle);
            WaitFor(() => Directory.Exists(Path.Combine(root,"projects")) && Directory.GetFiles(Path.Combine(root,"projects"),"*.json").Length == 1, "project created by Enter");
            WaitFor(() => WindowNamed(p.Id,"Titanium Search") == 0, "execute dismisses search");
            Check(true,"Enter creates the project and dismisses Search");
            nint WorkspaceWindow() => Process.GetProcessesByName("Titanium")
                .Where(process => !workspaceBefore.Contains(process.Id))
                .Select(process => WindowNamed(process.Id, "Titanium")).FirstOrDefault(hwnd => hwnd != 0);
            var main = WorkspaceWindow();
            Check(main != 0, "Created project opens in an independent Workspace process");
            PostMessage(main, 0x10, 0, 0);
            WaitFor(() => WorkspaceWindow() == 0, "workspace closed");
            handle = Show();
            Check(!p.HasExited, "Search survives closing Workspace");
            SetQuery("create note Titanium QA entry");
            Pump(140);
            Tap(13, handle);
            WaitFor(() => Directory.GetFiles(Path.Combine(root,"notes"),"*.md").Length == 1, "note created by Enter");
            Check(true,"Note command creates Markdown through the workspace");
            WaitFor(() => WindowNamed(p.Id,"Titanium Search") == 0, "note action dismissal");
            WaitFor(() => (main = WorkspaceWindow()) != 0, "note opens in its Workspace window");
            GetWindowThreadProcessId(main, out var workspacePid);
            using (var workspaceProcess = Process.GetProcessById((int)workspacePid))
            {
                PostMessage(main, 0x10, 0, 0);
                WaitFor(() => workspaceProcess.HasExited, "workspace releases the lease");
            }
            using (var fixture = new Workspace(root))
                for (var i = 0; i < 10; i++) fixture.CreateNote($"Titanium QA scrolling {i}", "", null, null);
            handle = Show();
            SetQuery("Titanium QA");
            Pump(550);
            Tap(0x28,handle); Tap(0x26,handle);
            var resultList = ById(window, "Results");
            Check(resultList.FindAll(TreeScope.Children, Condition.TrueCondition).Count >= 2, "Workspace results expand and accept arrow navigation");
            var scroll = (ScrollPattern)resultList.GetCurrentPattern(ScrollPattern.Pattern);
            WaitFor(() => scroll.Current.VerticallyScrollable, "the complete catalog fills the result viewport");
            var scrollBars = resultList.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ScrollBar));
            Check(scrollBars.Cast<AutomationElement>().All(bar => bar.Current.IsOffscreen), "Results draw no visible scrollbar");
            var resultBounds = resultList.Current.BoundingRectangle;
            GetCursorPos(out var initialScrollPointer);
            var pointer = new CursorPoint { X = (int)resultBounds.Left + 90, Y = (int)resultBounds.Top + 60 };
            SetCursorPos(pointer.X, pointer.Y);
            try
            {
                Pump(150);
                WaitFor(() => WindowFromPoint(pointer) == handle, "wheel target belongs to Search");
                var initialScroll = scroll.Current.VerticalScrollPercent;
                mouse_event(0x0800, 0, 0, unchecked((uint)-120), 0);
                WaitFor(() => scroll.Current.VerticalScrollPercent > initialScroll, "a mouse wheel scrolls virtualized results");
                Pump(300);
                FreezeLens(handle, true);
                OverlayShot(handle, "search-results-scrolled");
                FreezeLens(handle, false);
                var downScroll = scroll.Current.VerticalScrollPercent;
                mouse_event(0x0800, 0, 0, 120, 0);
                WaitFor(() => scroll.Current.VerticalScrollPercent < downScroll, "scrolling up returns toward earlier results");
                Check(true, "Mouse wheel scrolls a virtualized result list in both directions");
            }
            finally { SetCursorPos(initialScrollPointer.X, initialScrollPointer.Y); }
            SetQuery("qzx" + Guid.NewGuid().ToString("N")[..8], expectResults: false);
            var emptyMessage = new PropertyCondition(AutomationElement.NameProperty, "No matching results");
            try
            {
                WaitFor(() => window.FindFirst(TreeScope.Descendants, emptyMessage) is { } element &&
                    element.Current.BoundingRectangle.Height >= 10, "one-word no-match status is readable");
                Check(true, "An unmatched one-word query shows a readable status");
            }
            finally
            {
                FreezeLens(handle, true);
                OverlayShot(handle, "search-no-results");
                FreezeLens(handle, false);
            }
            SetQuery("scrolling");
            WaitFor(() => ById(window, "Results").FindAll(TreeScope.Children, Condition.TrueCondition).Count > 1 &&
                window.FindFirst(TreeScope.Descendants, emptyMessage) is null or { Current.IsOffscreen: true },
                "matching one-word search replaces the empty state");
            Check(true, "A matching one-word query shows results after an empty query");
            Tap(0x1B,handle);
            WaitFor(() => WindowNamed(p.Id,"Titanium Search") == 0, "Escape hides Search");
            Thread.Sleep(1000);
            Check(File.ReadAllText(Path.Combine(root + ".titanium-test", "titanium-diagnostics.jsonl")).Contains("capture stopped"), "Desktop capture stops on hide");
            Console.WriteLine("METRIC hidden warm GPU · " + SearchSettingsWindow.SampleGpu(p.Id));
            var durations = new List<double>();
            for (var i=0;i<8;i++)
            {
                watch.Restart();
                Hotkey();
                while (WindowNamed(p.Id,"Titanium Search") == 0 && watch.ElapsedMilliseconds < 1800) Thread.Sleep(1);
                Check(WindowNamed(p.Id,"Titanium Search") != 0, "Warm hotkey reveals search");
                durations.Add(watch.Elapsed.TotalMilliseconds);
                Thread.Sleep(140);
                Hotkey();
                WaitFor(() => WindowNamed(p.Id,"Titanium Search") == 0, "toggle dismisses Search");
            }
            durations.Sort();
            Console.WriteLine($"METRIC warm hotkey to visible HWND n=8 median={(durations[3]+durations[4])/2:F1} ms max={durations[^1]:F1} ms");
            handle = Show();
            SetQuery("Developer Settings");
            Pump(140);
            Tap(13, handle);
            WaitFor(() => WindowNamed(p.Id,"Titanium Developer Settings") != 0, "Developer Settings open");
            Check(true,"Developer Settings opens from Search");
            var settings = WindowNamed(p.Id,"Titanium Developer Settings");
            Invoke(ByName(AutomationElement.FromHandle(settings),"Check workspace integrity",ControlType.Button,p.Id));
            var text = new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Text);
            WaitFor(() => AutomationElement.FromHandle(settings).FindAll(TreeScope.Descendants,text)
                .Cast<AutomationElement>().Any(item => item.Current.Name.Contains("12 entries parsed")), "on-demand workspace diagnostics");
            Check(true,"Developer Settings verifies all 12 isolated entries on disk");
            PostMessage(settings,0x10,0,0);
            main = WorkspaceWindow();
            if (main != 0) PostMessage(main,0x10,0,0);
            backdrop.Close();
            Thread.Sleep(31000);
            Check(!p.HasExited && WindowNamed(p.Id, "Titanium Search") == 0, "Search remains resident and hidden beyond the former timeout");
            watch.Restart();
            handle = Show();
            Console.WriteLine($"METRIC resident hotkey after inactivity {watch.Elapsed.TotalMilliseconds:F1} ms (includes poll interval)");
            Check(handle != 0, "The same Search process handles the next shortcut");
        }
        finally
        {
            if (!p.HasExited) { p.Kill(); p.WaitForExit(); }
            var logs = Path.Combine(root + ".titanium-test", "titanium-diagnostics.jsonl");
            if (File.Exists(logs)) foreach (var line in File.ReadLines(logs).Where(line =>
                line.Contains("Glass renderer") || line.Contains("Critical") || line.Contains("Focus QA") || line.Contains("Workspace IPC"))) Console.WriteLine(line);
        }
    }
}
