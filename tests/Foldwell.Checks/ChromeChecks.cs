using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Shell;
using Foldwell.Storage;

namespace Foldwell.Checks;

internal static partial class Program
{
    private static void ChromeChecks(string temp)
    {
        var app = CreateTestApplication();
        using var workspace = new Workspace(Path.Combine(temp, "chrome"));
        var window = new MainWindow(workspace,
            new Preferences(Ui: new InterfacePreferences(NativeMenu: true, ReducedMotion: true)), isolated: true)
        {
            ShowInTaskbar = true, ShowActivated = false
        };
        window.Show();
        Pump();
        var hwnd = new WindowInteropHelper(window).Handle;
        GetWindowRect(hwnd, out var normal);
        VerifyFoldwellFrame(window, hwnd, "normal Titanium frame");
        var back = CaptionControl(window, "Go back");
        var forward = CaptionControl(window, "Go forward");
        Check(!back.IsEnabled && !forward.IsEnabled, "Caption history starts at the current workspace");
        Check(Get<StackPanel>(window, "DocumentTabs").Children.Count == 0, "Library does not create a document tab");
        Click(Get<Button>(window, "InboxNav"));
        Pump();
        Check(back.IsEnabled && !forward.IsEnabled, "Visiting Inbox enables Back");
        Click(back);
        Pump();
        Check(Get<TextBlock>(window, "LibraryTitle").Text == "All notes" && !back.IsEnabled && forward.IsEnabled,
            "Back restores the previous Library view");
        Click(forward);
        Pump();
        Check(Get<TextBlock>(window, "LibraryTitle").Text == "Inbox" && !forward.IsEnabled,
            "Forward returns to Inbox");
        Check(Get<TextBlock>(window, "WorkspaceLocationText").Text == "Inbox", "Caption shows the real Inbox location");
        Click(Get<Button>(window, "GraphNav"));
        Pump();
        Check(Get<FrameworkElement>(window, "GraphPage").IsVisible && Get<StackPanel>(window, "DocumentTabs").Children.Count == 0 &&
            Get<TextBlock>(window, "WorkspaceLocationText").Text == "Graph", "Graph opens as a named workspace page without a close tab");
        Click(back);
        Pump();
        Check(Get<TextBlock>(window, "WorkspaceLocationText").Text == "Inbox", "Back from Graph returns to Inbox");
        OpenWorkspaceMenuItem(window, "Recordings");
        Check(Get<TextBlock>(window, "LibraryTitle").Text == "Recordings", "Title bar opens recording history");
        Click(back);
        Pump();
        VerifyCaptureToolbar(window, hwnd);

        SystemCommands.MaximizeWindow(window);
        Pump();
        Check(window.WindowState == WindowState.Maximized, "Titanium Maximize enters maximized state");
        VerifyFoldwellFrame(window, hwnd, "maximized Titanium frame");
        SetFramePreference(window, "Windows");
        VerifyCaptureToolbar(window, hwnd);
        VerifyWindowsFrame(window, hwnd, "maximized Windows frame after a live switch");

        SystemCommands.RestoreWindow(window);
        Pump();
        Check(window.WindowState == WindowState.Normal && GetWindowRect(hwnd, out var restored) && EqualBounds(restored, normal),
            "Windows Restore returns to the original normal rectangle after changing frame");
        VerifyWindowsFrame(window, hwnd, "normal Windows frame");
        SystemCommands.MinimizeWindow(window);
        Pump();
        Check(window.WindowState == WindowState.Minimized, "Windows Minimize enters minimized state");
        SystemCommands.RestoreWindow(window);
        Pump();
        SystemCommands.MaximizeWindow(window);
        Pump();
        SetFramePreference(window, "Mercury");
        VerifyFoldwellFrame(window, hwnd, "maximized Titanium frame after switching back");
        SystemCommands.RestoreWindow(window);
        Pump();
        Check(window.WindowState == WindowState.Normal && GetWindowRect(hwnd, out restored) && EqualBounds(restored, normal),
            "Titanium Restore returns to the original normal rectangle after changing frame");

        VerifyLongMenu(window, hwnd);
        VerifyCompactToolbar(window, hwnd);
        SystemCommands.MinimizeWindow(window);
        Pump();
        Check(window.WindowState == WindowState.Minimized, "Titanium Minimize enters minimized state");
        SystemCommands.RestoreWindow(window);
        Pump();
        Check(GetWindowRect(hwnd, out var resized) && resized.Right - resized.Left >= 375 && resized.Bottom - resized.Top >= 350,
            "Minimize and restore preserves the compact window size");
        try { VerifyCaptionInput(window, hwnd); }
        finally
        {
            if (window.IsLoaded) window.Close();
            app.Shutdown();
        }
    }

    private static void VerifyCaptionInput(MainWindow window, nint hwnd)
    {
        GetCursorPos(out var pointer);
        try
        {
            window.Width = 900;
            window.Height = 580;
            window.Topmost = true;
            Search.SearchGlass.Focus(hwnd);
            Pump(250);
            var system = WindowChrome.GetWindowChrome(window)?.UseAeroCaptionButtons == true;
            Point CaptionPoint(string name, double fraction)
            {
                if (!system)
                {
                    var button = CaptionControl(window, name);
                    return button.PointToScreen(new Point(button.ActualWidth * fraction, button.ActualHeight / 2));
                }
                var bounds = DwmCaptionBounds(hwnd);
                var index = name switch { "Minimize" => 0, "Close Mercury" => 2, _ => 1 };
                return new(bounds.Left + (bounds.Right - bounds.Left) * (index + fraction) / 3, (bounds.Top + bounds.Bottom) / 2);
            }
            void Press(Point point)
            {
                SetCursorPos((int)point.X, (int)point.Y);
                mouse_event(2, 0, 0, 0, 0);
                mouse_event(4, 0, 0, 0, 0);
                Pump(280);
            }

            Press(CaptionPoint("Maximize", .5));
            Check(window.WindowState == WindowState.Maximized, "Physical caption click maximizes Mercury");
            Press(CaptionPoint("Restore window", .5));
            Check(window.WindowState == WindowState.Normal, "Physical caption click restores Mercury");
            Press(CaptionPoint("Minimize", .5));
            Check(window.WindowState == WindowState.Minimized, "Physical caption click minimizes Mercury");
            SystemCommands.RestoreWindow(window);
            Pump(250);
            Search.SearchGlass.Focus(hwnd);

            var work = ChromeWorkArea(hwnd);
            SetWindowPos(hwnd, 0, work.Left + 100, work.Top + 120, 0, 0, 0x0015);
            Pump(120);
            GetWindowRect(hwnd, out var before);
            var toolbar = Get<FrameworkElement>(window, "TitleToolbar");
            var drag = Enumerable.Range(4, Math.Max(1, (int)toolbar.ActualWidth / 8 - 7))
                .Select(index => toolbar.PointToScreen(new Point(index * 8, toolbar.ActualHeight / 2)))
                .FirstOrDefault(point => IsWindowPoint(point) && HitTest(hwnd, point) == 2);
            Check(HitTest(hwnd, drag) == 2, "Mercury leaves a native title-bar drag target");
            Drag(drag, 75, 42);
            GetWindowRect(hwnd, out var moved);
            Check(moved.Left - before.Left >= 60 && moved.Top - before.Top >= 30, "Dragging the Mercury title bar moves the window");

            var edge = Enumerable.Range(2, 22).Select(inset => new Point(moved.Right - inset, (moved.Top + moved.Bottom) / 2))
                .FirstOrDefault(point => IsWindowPoint(point) && HitTest(hwnd, point) == 11);
            Check(HitTest(hwnd, edge) == 11, "The visible right edge exposes the Windows resize target");
            Drag(edge, 64, 0);
            GetWindowRect(hwnd, out var resized);
            Check(resized.Right - moved.Right >= 20 && Math.Abs(resized.Left - moved.Left) <= 2,
                $"Dragging the Mercury edge resizes the window ({resized.Right - moved.Right:+0;-0;0} physical pixels)");

            // Use the same shell command as a user at the keyboard.
            keybd_event(0x5B, 0, 0, 0); // Left Windows
            keybd_event(0x25, 0, 1, 0); // Left arrow, extended key
            keybd_event(0x25, 0, 3, 0);
            keybd_event(0x5B, 0, 2, 0);
            Pump(600);
            GetWindowRect(hwnd, out var snapped);
            var half = (work.Right - work.Left) / 2;
            Check(Math.Abs(snapped.Left - work.Left) <= 16 &&
                Math.Abs(snapped.Right - snapped.Left - half) <= 28, "Windows+Left snaps Mercury to the left half of the work area");

            var closed = false;
            window.Closed += (_, _) => closed = true;
            Press(CaptionPoint("Close Mercury", .78));
            Check(closed, "Clicking the outer part of Mercury's Close button closes the workspace");

            bool IsWindowPoint(Point point) =>
                WindowFromPoint(new CursorPoint { X = (int)point.X, Y = (int)point.Y }) == hwnd;
        }
        finally { SetCursorPos(pointer.X, pointer.Y); }

        static void Drag(Point point, int x, int y)
        {
            SetCursorPos((int)point.X, (int)point.Y);
            var input = Task.Run(async () =>
            {
                await Task.Delay(80);
                foreach (var step in new[] { .18, .44, .72, 1 })
                {
                    SetCursorPos((int)(point.X + x * step), (int)(point.Y + y * step));
                    await Task.Delay(52);
                }
                await Task.Delay(90);
                mouse_event(4, 0, 0, 0, 0);
            });
            mouse_event(2, 0, 0, 0, 0);
            Pump(450);
            input.GetAwaiter().GetResult();
        }
    }

    private static Button CaptionControl(MainWindow window, string name) =>
        Buttons(window).Single(button => AutomationProperties.GetName(button) == name);

    private static void VerifyCompactToolbar(MainWindow window, IntPtr hwnd)
    {
        window.Width = 790;
        Pump();
        Check(Get<FrameworkElement>(window, "ExpandedSidebar").IsVisible && Get<TextBlock>(window, "QuickNoteLabel").IsVisible,
            "Laptop-width navigation shows folders and labels for frequent actions");
        VerifyCaptureToolbar(window, hwnd);

        window.Width = 380;
        window.Height = 360;
        Pump();
        VerifyCaptureToolbar(window, hwnd);
        var overflow = Get<Button>(window, "WorkspaceMenuButton");
        Check(overflow.IsVisible && overflow.ActualWidth >= 33 && FindMenuLabels(window, "WorkspaceMenuButton").Contains("Search workspace"),
            "The narrow toolbar keeps large targets and moves search to the menu");
        Check(Get<FrameworkElement>(window, "CompactWorkspaceGlyph").IsVisible && !Get<TextBlock>(window, "WorkspaceLocationText").IsVisible,
            "The smallest toolbar uses a section icon with its accessible name");
        Click(Get<Button>(window, "CaptionSidebarToggle"));
        Pump();
        Check(Get<FrameworkElement>(window, "ExpandedSidebar").IsVisible && !Get<FrameworkElement>(window, "MainPane").IsEnabled,
            "Sidebar opens as an overlay with a minimum-width window");
        OpenHeaderMenuItem(window, "WorkspaceMenuButton", "Search workspace");
        Check(Get<TextBox>(window, "SearchBox").IsEnabled && Get<TextBox>(window, "SearchBox").IsFocused,
            "Search dismisses the sidebar overlay and focuses the field");
    }

    private static void VerifyCaptureToolbar(MainWindow window, IntPtr hwnd)
    {
        var toolbar = Get<FrameworkElement>(window, "TitleToolbar");
        foreach (var id in new[] { "QuickNoteButton", "CaptionAskMercury", "WorkspaceLocationButton", "CaptionSidebarToggle" })
        {
            var button = Get<Button>(window, id);
            var row = button.TranslatePoint(default, toolbar);
            var center = button.PointToScreen(new Point(button.ActualWidth / 2, button.ActualHeight / 2));
            Check(button.ActualWidth >= 33 && button.ActualHeight >= 33 && row.X >= 0 &&
                row.X + button.ActualWidth <= toolbar.ActualWidth + 1 &&
                row.Y >= 0 && row.Y + button.ActualHeight <= toolbar.ActualHeight + 1 && HitTest(hwnd, center) == 1,
                $"{id} shares the navigation row and receives client input");
        }
    }

    private static void SetFramePreference(MainWindow window, string frame)
    {
        Click(CaptionControl(window, "Settings"));
        Pump();
        var settings = Get<ContentControl>(window, "SettingsHost");
        Click(Buttons(settings).Single(button => Equals(button.Content, "Interface")));
        Pump();
        ComboBox? picker = null;
        WaitFor(() =>
        {
            Pump(35);
            picker = Descendants<ComboBox>(settings).FirstOrDefault(box => AutomationProperties.GetName(box) == "Window frame");
            return picker is not null;
        }, "The Interface view exposes its window frame preference");
        picker!.SelectedItem = frame;
        Pump();
        Click(Buttons(settings).Single(button => AutomationProperties.GetName(button) == "Close settings"));
        Pump();
    }

    private static void VerifyFoldwellFrame(MainWindow window, IntPtr hwnd, string state)
    {
        var work = ChromeWorkArea(hwnd);
        var restoreOrMaximize = window.WindowState == WindowState.Maximized ? "Restore window" : "Maximize";
        var chrome = WindowChrome.GetWindowChrome(window);
        Check(chrome is not null, $"Titanium uses the integrated frame in {state}");
        if (chrome is { UseAeroCaptionButtons: true })
        {
            var fallback = Buttons(window).Any(button => AutomationProperties.GetName(button) is "Minimize" or "Maximize" or "Restore window" or "Close Mercury");
            var bounds = DwmCaptionBounds(hwnd);
            var toolbar = Get<FrameworkElement>(window, "TitleToolbar");
            var toolbarRight = toolbar.PointToScreen(new Point(toolbar.ActualWidth, 0)).X;
            Check(!fallback && Fits(bounds, work) && toolbarRight < bounds.Left,
                $"Only the system draws the window buttons and the toolbar clears their bounds in {state}");
            VerifyCaptionHitTargets(hwnd, bounds, state);
        }
        else
        {
        var buttons = new[] { CaptionControl(window, "Minimize"), CaptionControl(window, restoreOrMaximize), CaptionControl(window, "Close Mercury") };
        Check(buttons.All(button =>
        {
            var center = button.PointToScreen(new Point(button.ActualWidth / 2, button.ActualHeight / 2));
            var expected = button == buttons[1] && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) ? 9 : 1;
            return Fits(button, work) && HitTest(hwnd, center) == expected;
        }), $"Caption buttons stay visible and maximize exposes the Windows snap target in {state}");
        }
        Check(Fits(Get<FrameworkElement>(window, "WindowContent"), work), $"Upper and lower workspace edges are inside the work area in {state}");
        var menu = Get<Menu>(window, "DesktopMenu");
        Check(HitTest(hwnd, menu.PointToScreen(new Point(10, 1))) == 1, $"Top of application menu remains client area in {state}");
    }

    private static WindowRect DwmCaptionBounds(IntPtr hwnd)
    {
        Check(DwmGetWindowAttribute(hwnd, 5, out var bounds, Marshal.SizeOf<WindowRect>()) == 0 &&
            bounds.Right > bounds.Left, "Windows supplies caption button bounds");
        if (!GetWindowRect(hwnd, out var window)) throw new InvalidOperationException("Window bounds are unavailable.");
        bounds.Left += window.Left;
        bounds.Right += window.Left;
        bounds.Top += window.Top;
        bounds.Bottom += window.Top;
        // The DWM bounds include the maximized window's invisible resize border.
        var work = ChromeWorkArea(hwnd);
        bounds.Top = Math.Max(bounds.Top, work.Top);
        bounds.Right = Math.Min(bounds.Right, work.Right);
        return bounds;
    }

    private static void VerifyCaptionHitTargets(IntPtr hwnd, WindowRect bounds, string state)
    {
        var hits = new HashSet<int>();
        var y = (bounds.Top + bounds.Bottom) / 2;
        for (var x = bounds.Left; x < bounds.Right; x++)
            hits.Add(HitTest(hwnd, new Point(x, y)));
        Check(hits.IsSupersetOf([8, 9, 20]), $"Minimize, Windows Snap, and Close each receive input in {state}");
    }

    private static void VerifyWindowsFrame(MainWindow window, IntPtr hwnd, string state)
    {
        var work = ChromeWorkArea(hwnd);
        var details = new ChromeTitlebarInfo
        {
            Size = Marshal.SizeOf<ChromeTitlebarInfo>(), States = new uint[6], Buttons = new WindowRect[6]
        };
        SendMessage(hwnd, 0x033F, IntPtr.Zero, ref details); // WM_GETTITLEBARINFOEX
        var minimize = details.Buttons[2];
        var close = details.Buttons[5];
        var controls = new WindowRect
        {
            Left = minimize.Left, Top = minimize.Top, Right = close.Right, Bottom = close.Bottom
        };
        Check(WindowChrome.GetWindowChrome(window) is null && Fits(controls, work),
            $"All three native caption buttons are visible in {state}");
        VerifyCaptionHitTargets(hwnd, controls, state);
        Check(Fits(Get<FrameworkElement>(window, "WindowContent"), work), $"Upper and lower workspace edges are inside the work area in {state}");
    }

    private static void VerifyLongMenu(MainWindow window, IntPtr hwnd)
    {
        window.Activate();
        SetForegroundWindow(hwnd);
        var anchor = Get<FrameworkElement>(window, "StatusMessage");
        var popup = new ContextMenu
        {
            Style = (Style)window.FindResource("MenuStyle"), PlacementTarget = anchor, Placement = PlacementMode.Bottom
        };
        for (var number = 1; number <= 32; number++)
            popup.Items.Add(new MenuItem { Header = $"Action {number}" });
        var last = (MenuItem)popup.Items[^1];
        last.Style = (Style)window.FindResource("DangerMenuItemStyle");
        var invoked = false;
        last.Click += (_, _) => invoked = true;
        anchor.ContextMenu = popup;
        popup.IsOpen = true;
        Pump(120);
        var scroll = (ScrollViewer)popup.Template.FindName("ContextMenuScrollViewer", popup);
        Check(popup.IsOpen && scroll.ScrollableHeight > 0 && Fits(popup, ChromeWorkArea(hwnd)),
            "Long action menu near the lower edge stays in the work area and scrolls");

        var source = PresentationSource.FromVisual(popup) ?? throw new InvalidOperationException("Menu has no input source.");
        var first = (MenuItem)popup.Items[0];
        first.Focus();
        Pump(50);
        first.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Up) { RoutedEvent = Keyboard.KeyDownEvent });
        Pump();
        Check(last.IsHighlighted && scroll.VerticalOffset > 0, "Up arrow reaches and reveals the last menu action");
        last.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Enter) { RoutedEvent = Keyboard.KeyDownEvent });
        Pump();
        Check(invoked && !popup.IsOpen, "Enter invokes the focused action and closes the menu");
        anchor.ContextMenu = null;
    }

    private static WindowRect ChromeWorkArea(IntPtr hwnd)
    {
        var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref monitor))
            throw new InvalidOperationException("No monitor for test window.");
        return monitor.Work;
    }

    private static bool Fits(FrameworkElement element, WindowRect work)
    {
        var start = element.PointToScreen(new Point());
        var end = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));
        return element.IsVisible && start.X >= work.Left - 1 && start.Y >= work.Top - 1 &&
            end.X <= work.Right + 1 && end.Y <= work.Bottom + 1;
    }

    private static bool Fits(WindowRect rect, WindowRect work) => rect.Left >= work.Left - 1 && rect.Top >= work.Top - 1 &&
        rect.Right <= work.Right + 1 && rect.Bottom <= work.Bottom + 1;

    private static bool EqualBounds(WindowRect first, WindowRect second) => first.Left == second.Left && first.Top == second.Top &&
        first.Right == second.Right && first.Bottom == second.Bottom;

    private static int HitTest(IntPtr hwnd, Point point)
    {
        var packed = new IntPtr(((int)point.X & 0xFFFF) | ((int)point.Y << 16));
        return SendMessage(hwnd, 0x0084, IntPtr.Zero, packed).ToInt32(); // WM_NCHITTEST
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ChromeTitlebarInfo
    {
        public int Size;
        public WindowRect Title;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)] public uint[] States;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)] public WindowRect[] Buttons;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out WindowRect bounds, int size);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hwnd, uint message, IntPtr wParam, ref ChromeTitlebarInfo lParam);
}
